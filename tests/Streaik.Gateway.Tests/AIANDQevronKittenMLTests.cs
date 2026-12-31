using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class AIANDQevronKittenMLTests
{
    private static readonly (string, string) Ai = ("X-aiand-Key", "ai-secret");
    private static readonly (string, string) Q = ("X-qevron-Key", "q-secret");
    private static readonly (string, string) Kitten = ("X-kittenml-Key", "kitten-secret");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: s => s.AddAIAND().AddQevron().AddKittenML().AddStreaikReferences(),
            additionalHttpClients: ["aiand", "qevron", "kittenml"]);
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Models() => FixtureHost.Json("""{"data":[{"id":"vendor/model","operations":["chat","decisions"],"capabilities":{"video":true}}]}""");
    private static HttpResponseMessage Events(string data) => new(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task Qevron_preserves_embedding_and_image_usage_and_routes_audio_by_operation()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("app.qevron.ai", r.Host);
            Assert.Equal("Bearer q-secret", r.Headers["Authorization"]);
            return r.Path switch
            {
                "/v1/models" => FixtureHost.Json("""{"data":[{"id":"Speak","type":7},{"id":"Listen","type":8},{"id":"Listen","type":9},{"id":"Speakers","type":23}]}"""),
                "/v1/audio/voices?model=Speak" => FixtureHost.Json("""{"voices":[{"id":"en1","label":"English","builtin":true}]}"""),
                "/v1/audio/speech" when (string?)r.Body!["voice"] == "en1" && (string?)r.Body["model"] == "Speak" =>
                    new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } },
                "/v1/audio/translations" or "/v1/audio/transcriptions" or "/v1/audio/diarization" => FixtureHost.Json("""{"text":"heard"}"""),
                "/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"Embed","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
                "/v1/images/generations" when (string?)r.Body!["response_format"] == "b64_json" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}"""),
                "/v1/vision/background" when (string?)r.Body!["mode"] == "remove" => FixtureHost.Json("""{"image":"data:image/png;base64,AQID"}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        var rows = await GatewayTests.Success(await host.GetAsync("/v1/models", Q));
        Assert.Contains("qevron/Speak/en1", rows);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"qevron/Speak/en1","input":"test"}""", Q);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        foreach (var (model, path) in new[] { ("Listen", "transcriptions"), ("Listen/translate", "translations"), ("Speakers", "diarization") })
        {
            using var form = new MultipartFormDataContent { { new StringContent("qevron/" + model), "model" }, { new ByteArrayContent([1, 2, 3]), "file", "clip.wav" } };
            Assert.Contains("heard", await GatewayTests.Success(await host.PostFormAsync("/v1/audio/transcriptions", form, Q)));
            Assert.Equal("/v1/audio/" + path, host.Requests.Last().Path);
            Assert.DoesNotContain("/translate", host.Requests.Last().RawBody);
        }
        var embeddings = await Read(await host.PostAsync("/v1/embeddings", """{"model":"qevron/Embed","input":["test"]}""", Q));
        Assert.Equal(8, (int)embeddings["usage"]!["total_tokens"]!);
        var image = await Read(await host.PostAsync("/v1/images/generations", """{"model":"qevron/Paint","prompt":"waves"}""", Q));
        Assert.Equal(5, (int)image["usage"]!["total_tokens"]!);
        using var edit = new MultipartFormDataContent { { new StringContent("qevron/spook-background"), "model" },
            { new ByteArrayContent([1,2,3]) { Headers = { ContentType = new("image/png") } }, "image", "example.png" } };
        var edited = await Read(await host.PostFormAsync("/v1/images/edits", edit, Q));
        Assert.Equal("AQID", (string?)edited["data"]![0]!["b64_json"]);
    }

    [Fact]
    public async Task Interrupted_speech_has_no_finish_or_automatic_retry()
    {
        await using var host = await Start(r => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQI="}""", "[DONE]"));
        var response = await host.PostAsync("/api/speech/stream", """{"model":"kittenml/kitten-tts-mini-0.8/Bella","text":[{"text":"test"}]}""", Kitten);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("AQI=", wire);
        Assert.DoesNotContain("\"type\":\"finish\"", wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal("Bella", (string?)request.Body!["voice"]);
        Assert.Equal("kitten-tts-mini-0.8", (string?)request.Body!["model"]);
    }

    [Fact]
    public async Task Chat_uses_media_tools_and_preserves_receipts_and_native_usage()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Models();
            if (r.Path == "/v1/models?operation=transcription") return FixtureHost.Json("""{"data":[{"id":"asr"}]}""");
            if (r.Path == "/v1/audio/transcriptions")
            {
                Assert.DoesNotContain("verbose_json", r.RawBody);
                var response = FixtureHost.Json("""{"text":"decoded","usage":{"type":"duration","seconds":7}}""");
                response.Headers.Add("X-Cost", "0.03");
                response.Headers.Add("X-Cost-Currency", "usd");
                return response;
            }
            if (r.Path == "/v1/audio/speech")
            {
                Assert.Equal("voice_one", (string?)r.Body!["voice"]!["id"]);
                Assert.Equal("audio", (string?)r.Body!["stream_format"]);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
            }
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.True((bool)r.Body!["stream_options"]!["include_usage"]!);
            return Events("data: {\"id\":\"chat\",\"model\":\"vendor/model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: {\"id\":\"chat\",\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2,\"total_tokens\":9}}\n\ndata: [DONE]\n\nevent: metrics\ndata: {\"currency\":\"usd\",\"cost\":0.125}\n\n");
        });
        var speech = await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"kittenml/kitten-tts-2-latest/voice_one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Kitten));
        Assert.Contains("synthesize_speech", speech);
        Assert.Contains("AQID", speech);
        var transcript = await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"aiand/asr","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}""", Ai));
        Assert.Contains("transcribe_audio", transcript);
        Assert.Contains("decoded", transcript);
        Assert.Contains("0.03", transcript);
        var answer = await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"aiand/vendor/model","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Ai));
        Assert.Contains("hello", answer);
        Assert.Contains("0.125", answer);
    }

    [Fact]
    public async Task AIAND_native_protocols_keep_usage_and_ignore_receipts_from_wrong_sources()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Models();
            Assert.Equal("Bearer ai-secret", r.Headers["Authorization"]);
            Assert.Equal("vendor/model", (string?)r.Body!["model"]);
            var reply = FixtureHost.Reply(r);
            if (r.Path == "/v1/responses" && r.Stream)
            {
                var events = reply.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                reply.Dispose();
                reply = Events(events + "event: metrics\ndata: {\"cost\":0.125,\"currency\":\"usd\",\"ttft_ms\":12}\n\n");
            }
            reply.Headers.Add("X-Request-ID", "req-fixture");
            reply.Headers.Add("X-Cost-Currency", "usd");
            reply.Headers.Add("X-Cost", "0.01");
            reply.Headers.Add("X-Inference-Ms", "42");
            return reply;
        });
        foreach (var path in new[] { "/v1/chat/completions", "/v1/messages", "/v1/responses" })
        {
            var request = GatewayTests.Request(path, "aiand/vendor/model", false);
            var result = await Read(await host.PostAsync(path, request.ToJsonString(), Ai));
            Assert.Equal(0.01m, (decimal)result["metadata"]!["gateway"]!["cost"]!);
            Assert.Equal(42, (int)result["metadata"]!["aiand"]!["inference_ms"]!);
            if (path == "/v1/chat/completions") continue;
            request["stream"] = true;
            var wire = await GatewayTests.Success(await host.PostAsync(path, request.ToJsonString(), Ai));
            if (path == "/v1/messages")
            {
                Assert.DoesNotContain("\"cost\"", wire);
                Assert.Contains("message_stop", wire);
            }
            else
            {
                Assert.Contains("response.completed", wire);
                Assert.Contains("\"total_tokens\":11", wire);
                Assert.Contains("0.125", wire);
                Assert.DoesNotContain("0.01", wire);
            }
        }
    }

    [Fact]
    public async Task Kitten_HTTP_transcription_finishes_only_after_done_and_sentinel()
    {
        var complete = true;
        await using var host = await Start(r =>
        {
            Assert.Contains("name=stream", r.RawBody);
            Assert.DoesNotContain("name=prompt", r.RawBody);
            return Events("data: {\"type\":\"transcript.text.delta\",\"delta\":\"draft\",\"clean_text\":\"draft\"}\n\n" +
                "data: {\"type\":\"transcript.text.done\",\"text\":\"final\",\"request_id\":\"req-final\",\"accent\":\"uk\",\"segments\":[{\"text\":\"final\",\"start\":0.5,\"end\":1.25}]}\n\n" +
                (complete ? "data: [DONE]\n\n" : ""));
        });
        const string body = """{"model":"kittenml/kitten-asr-pro-enhanced","audio":"AQID","inputAudioFormat":{"type":"wav"},"providerOptions":{"kittenml":{"prompt":"omit"}}}""";
        var wire = await GatewayTests.Success(await host.PostAsync("/api/transcriptions/stream", body, Kitten));
        Assert.Contains("req-final", wire);
        Assert.Contains("\"startSecond\":0.5", wire);
        Assert.Contains("\"text\":\"final\"", wire);
        complete = false;
        var interrupted = await host.PostAsync("/api/transcriptions/stream", body, Kitten);
        Assert.DoesNotContain("\"type\":\"finish\"", await interrupted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Qevron_detect_and_rank_keep_native_structures_and_do_not_estimate()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"spook-detect","type":1}]}"""),
            "/v1/vision/detect" when (string?)r.Body!["image"] == "data:image/png;base64,AQID" => FixtureHost.Json("""{"detections":[{"label":"boat","score":0.9,"bbox":[1,2,3,4]}]}"""),
            "/v1/rerank" when (int?)r.Body!["top_n"] == 1 => FixtureHost.Json("""{"results":[{"index":1,"relevance_score":0.99,"document":{"text":"boat"}}],"meta":{"tokens":{"input_tokens":8,"output_tokens":0}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var chat = await GatewayTests.Success(await host.PostAsync("/v1/chat/completions", """{"model":"qevron/spook-detect","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}""", Q));
        Assert.Contains("bbox", chat);
        var ranked = await Read(await host.PostAsync("/api/rerank", """{"model":"qevron/Rank","query":"water","documents":{"type":"text","values":["car","boat"]},"topN":1}""", Q));
        Assert.Equal(1, (int)ranked["ranking"]![0]!["index"]!);
        Assert.Equal(8, (int)ranked["providerMetadata"]!["qevron"]!["meta"]!["tokens"]!["input_tokens"]!);
        Assert.Null(ranked["providerMetadata"]!["gateway"]);
    }

    [Fact]
    public async Task Discovery_keeps_operations_distinct_and_video_understanding_is_not_generation()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer ai-secret", r.Headers["Authorization"]);
            Assert.False(r.Headers.ContainsKey("anthropic-version"));
            return r.Path switch
            {
                "/v1/models" => Models(),
                "/v1/models?operation=transcription" => FixtureHost.Json("""{"data":[{"id":"asr"}]}"""),
                "/v1/models?operation=decisions" => FixtureHost.Json("""{"data":[{"id":"judge"},{"id":"vendor/model"}]}"""),
                "/v1/videos/models" => FixtureHost.Json("""{"data":[{"id":"video"}]}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        var rows = (await Read(await host.GetAsync("/v1/models", Ai)))["data"]!.AsArray();
        var kinds = rows.Where(m => (string?)m!["id"] == "aiand/vendor/model").Select(m => (string?)m!["type"]).Order().ToArray();
        Assert.Equal(new[] { "decision", "language" }, kinds);
        foreach (var id in new[] { "judge", "asr", "video" }) Assert.Contains(rows, m => (string?)m!["id"] == "aiand/" + id);
    }

    [Fact]
    public async Task Concurrent_trailers_follow_their_own_response_not_completion_id()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Models();
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("true", r.Headers["X-Aiand-Metrics"]);
            var id = (string)r.Body!["messages"]![0]!["content"]!;
            var trailer = id switch
            {
                "free" => "{\"currency\":\"usd\",\"cost\":0}", "paid" => "{\"currency\":\"usd\",\"cost\":0.125}",
                "yen" => "{\"currency\":\"jpy\",\"cost\":9}", "broken" => "{bad", _ => null
            };
            var response = Events("data: {\"id\":\"shared\",\"model\":\"vendor/model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: {\"id\":\"shared\",\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":2,\"total_tokens\":9}}\n\ndata: [DONE]\n\n" +
                (trailer == null ? "" : $"event: metrics\ndata: {trailer}\n\n"));
            response.Headers.Add("X-Request-ID", id);
            return response;
        });
        await Task.WhenAll(new[] { "free", "paid", "yen", "broken", "missing" }.Select(async id =>
        {
            var response = await host.PostAsync("/v1/chat/completions", $$$"""{"model":"aiand/vendor/model","stream":true,"messages":[{"role":"user","content":"{{{id}}}"}]}""", Ai);
            var wire = await GatewayTests.Success(response);
            Assert.Contains($"\"request_id\":\"{id}\"", wire);
            Assert.Contains("\"total_tokens\":9", wire);
            Assert.DoesNotContain("event: metrics", wire);
            var terminal = JsonNode.Parse(wire.Split('\n').Single(line => line.Contains("request_id"))[6..]);
            decimal? expected = id switch { "free" => 0m, "paid" => 0.125m, _ => null };
            Assert.True(expected == (decimal?)terminal?["metadata"]?["gateway"]?["cost"], wire);
        }));
    }

    [Theory]
    [InlineData("usd", "0", true)]
    [InlineData("JPY", "3.5", false)]
    [InlineData("usd", "-1", false)]
    [InlineData(null, "1", false)]
    public async Task Decisions_only_bill_explicit_USD(string? currency, string cost, bool billed)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            Assert.Null(r.Body!["stream"]);
            var reply = FixtureHost.Json("""{"model":"judge","answers":[{"name":"ok","type":"predicate","probability":0.875}],"usage":{"input_tokens":8,"output_tokens":1,"total_tokens":9}}""");
            reply.Headers.Add("X-Cost", cost);
            if (currency != null) reply.Headers.Add("X-Cost-Currency", currency);
            return reply;
        });
        var result = await Read(await host.PostAsync("/v1/decisions", """{"model":"aiand/judge","input":"test","questions":[{"type":"predicate","name":"ok","instructions":"Is it OK?"}]}""", Ai));
        Assert.Equal(0.875, (double)result["answers"]![0]!["probability"]!);
        Assert.Equal(billed, result["providerMetadata"]?["gateway"]?["cost"] != null);
    }

    [Theory]
    [InlineData("aiand", "/v1/videos", "completed", "/v1/videos/job/content")]
    [InlineData("qevron", "/v1/video/generations/jobs", "succeeded", "/v1/video/generations/job/content/video")]
    public async Task Video_content_uses_authenticated_bodyless_job_GET_and_never_charges_quotes(string provider, string path, string status, string content)
    {
        var key = provider == "aiand" ? Ai : Q;
        var polls = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer " + key.Item2, r.Headers["Authorization"]);
            if (r.Path == path)
            {
                Assert.Equal(4, (int)r.Body![provider == "aiand" ? "seconds" : "n_seconds"]!);
                return FixtureHost.Json("""{"id":"job","status":"queued","cost":"1.23","currency":"usd"}""");
            }
            Assert.Equal("GET", r.Method);
            Assert.Null(r.Body);
            if (r.Path == content) return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            Assert.Equal(path + "/job", r.Path);
            return FixtureHost.Json($$$"""{"id":"job","status":"{{{(++polls == 1 ? "queued" : status)}}}","cost":"1.23","currency":"usd","generations":[{"id":"different"}]}""");
        });
        var started = await Read(await host.PostAsync("/api/videos", $$$"""{"model":"{{{provider}}}/engine","prompt":"waves","duration":4,"aspectRatio":"16:9"}""", key));
        var url = "/api/videos/" + (string)started["operation"]!;
        Assert.Null(started["providerMetadata"]?["gateway"]);
        Assert.Null((await Read(await host.GetAsync(url, key)))["providerMetadata"]?["gateway"]);
        var done = await Read(await host.GetAsync(url, key));
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.Equal(provider == "aiand" ? 1.23m : (decimal?)null, (decimal?)done["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Qevron_maps_only_inference_rows_and_parses_PDF_as_multipart()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer q-secret", r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return FixtureHost.Json("""{"data":[{"id":"Pdf","type":11},{"id":"V","type":13},{"id":"poll","type":14},{"id":"other","type":99},{"id":"Rank","type":10}]}""");
            Assert.Equal("/v1/parse/pdf", r.Path);
            Assert.Contains("name=file", r.RawBody);
            Assert.Contains("Pdf", r.RawBody);
            return FixtureHost.Json("""{"markdown":"# Document","pages":2}""");
        });
        var listing = await GatewayTests.Success(await host.GetAsync("/v1/models", Q));
        Assert.DoesNotContain("qevron/poll", listing);
        Assert.DoesNotContain("qevron/other", listing);
        Assert.Contains("qevron/Rank", listing);
        var result = await Read(await host.PostAsync("/v1/chat/completions", """{"model":"qevron/Pdf","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"test.pdf","file_data":"data:application/pdf;base64,JVBERg=="}}]}]}""", Q));
        Assert.Equal("# Document", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Contains("pages", result.ToJsonString());
    }

    [Fact]
    public async Task Kitten_voices_are_per_engine_per_credential_and_saved_voices_use_objects()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/audio/speech")
            {
                Assert.Equal("kitten-tts-2-latest", (string?)r.Body!["model"]);
                Assert.Equal("voice_one", (string?)r.Body!["voice"]!["id"]);
                return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQI="}""", """{"type":"speech.audio.done","usage":{"input_tokens":0,"output_tokens":0,"total_tokens":0,"audio_seconds":2.5,"input_characters":5}}""");
            }
            Assert.StartsWith("/v1/voices?model=kitten-tts-2-", r.Path);
            var first = r.Headers["Authorization"] == "Bearer kitten-secret";
            if (first && r.Path.EndsWith("latest")) return FixtureHost.Json("""{"data":[{"id":"voice_one","type":"custom"},{"id":"frank_en"}],"has_more":true,"last_custom_id":"a/b+"}""");
            return FixtureHost.Json("""{"data":[{"id":"frank_en"}],"has_more":false}""");
        });
        var rows = (await Read(await host.GetAsync("/v1/models", Kitten)))["data"]!.AsArray();
        Assert.Equal(4, rows.Count(m => ((string)m!["id"]!).EndsWith("/frank_en")));
        Assert.Contains(rows, m => (string?)m!["id"] == "kittenml/kitten-tts-mini-0.8/Bella");
        Assert.Contains(host.Requests, r => r.Path.EndsWith("&after=a%2Fb%2B"));
        Assert.DoesNotContain("voice_one", await GatewayTests.Success(await host.GetAsync("/v1/models", (Kitten.Item1, "other-secret"))));
        var wire = await GatewayTests.Success(await host.PostAsync("/v1/audio/speech", """{"model":"kittenml/kitten-tts-2-latest/voice_one","input":"hello","stream_format":"sse"}""", Kitten));
        Assert.Contains("AQI=", wire);
        Assert.Contains("audio_seconds", wire);
        Assert.DoesNotContain("\"cost\"", wire);
    }

    [Fact]
    public async Task Kitten_ASR_limits_fields_and_broker_pins_transcription_only()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer kitten-secret", r.Headers["Authorization"]);
            if (r.Path == "/v1/audio/transcriptions")
            {
                Assert.DoesNotContain("name=temperature", r.RawBody);
                return FixtureHost.Json("""{"text":"hi","enriched_text":"Hi!","request_id":"r1"}""");
            }
            Assert.Equal("/v1/realtime/client_secrets", r.Path);
            Assert.Equal(300, (int)r.Body!["expires_after"]!["seconds"]!);
            var input = r.Body!["session"]!["audio"]!["input"]!.AsObject();
            Assert.True(input.ContainsKey("turn_detection"));
            Assert.Null(input["turn_detection"]);
            Assert.Equal(24000, (int)input["format"]!["rate"]!);
            return FixtureHost.Json("""{"value":"ek_fixture","expires_at":1900000000,"extra":"kitten-secret"}""");
        });
        using var audio = new MultipartFormDataContent { { new StringContent("kittenml/kitten-asr-pro-enhanced"), "model" },
            { new StringContent("0.5"), "temperature" }, { new ByteArrayContent([1,2,3]), "file", "clip.wav" } };
        Assert.Contains("enriched_text", await GatewayTests.Success(await host.PostFormAsync("/v1/audio/transcriptions", audio, Kitten)));
        var token = await GatewayTests.Success(await host.PostAsync("/api/realtime/token/kittenml/kitten-asr-pro-enhanced", "{}", Kitten));
        Assert.Contains("ek_fixture", token);
        Assert.DoesNotContain("kitten-secret", token);
        Assert.False((await host.PostAsync("/api/realtime/token/kittenml/kitten-tts-2-mini", "{}", Kitten)).IsSuccessStatusCode);
    }
}
