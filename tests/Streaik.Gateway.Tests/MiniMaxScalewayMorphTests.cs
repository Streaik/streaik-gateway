using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class MiniMaxScalewayMorphTests
{
    private static readonly (string, string) MiniMaxKey = ("x-minimax-key", "minimax-fixture");
    private static readonly (string, string) ScalewayKey = ("x-scaleway-key", "scaleway-fixture");
    private static readonly (string, string) MorphKey = ("x-morph-key", "morph-fixture");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services =>
        {
            services.AddMiniMax().AddScaleway().AddMorph();
            services.AddStreaikReferences();
        },
            additionalHttpClients: ["minimax", "minimax-assets", "scaleway", "morph"]);

    [Theory]
    [InlineData("morph-transcribe-live", """{"language":"nl-NL","chunk_ms":320}""")]
    [InlineData("morph-transcribe", """{"language":null,"prompt":"Project names","keyterms":["Morph"],"style":"clean"}""")]
    public async Task Morph_mints_transcription_secrets_with_native_settings(string model, string options)
    {
        var session = JsonNode.Parse("""
            {"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":16000},"turn_detection":null}}}
            """)!;
        var transcription = JsonNode.Parse(options)!;
        transcription["model"] = $"morph/{model}";
        session["audio"]!["input"]!["transcription"] = transcription;
        var payload = new JsonObject { ["session"] = session, ["expires_after"] = JsonNode.Parse("""{"anchor":"created_at","seconds":60}""") };
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.morphllm.com", "/v1/realtime/client_secrets"), (request.Host, request.Path));
            Assert.Equal("Bearer morph-fixture", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("X-OpenAI-Key"));
            var expected = payload.DeepClone();
            expected["session"]!["audio"]!["input"]!["transcription"]!["model"] = model;
            Assert.True(JsonNode.DeepEquals(expected, request.Body));
            return FixtureHost.Json(new JsonObject { ["value"] = "ek_fixture", ["expires_at"] = 1999999999,
                ["session"] = request.Body!["session"]!.DeepClone() }.ToJsonString());
        });
        using var response = await host.PostAsync("/v1/realtime/client_secrets", payload.ToJsonString(), MorphKey, ("X-OpenAI-Key", "not-morph"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        var actual = JsonNode.Parse(await GatewayTests.Success(response));
        Assert.Equal("ek_fixture", (string?)actual?["value"]);
        Assert.True(JsonNode.DeepEquals(session, actual?["session"]));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("""{"session":{"type":"transcription","audio":{"input":{"transcription":{"model":"morph/morph-transcribe/translate"}}}}}""")]
    [InlineData("""{"session":{"type":"realtime","model":"morph/morph-transcribe"}}""")]
    public async Task Morph_rejects_unsupported_secret_sessions_without_minting(string payload)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        using var response = await host.PostAsync("/v1/realtime/client_secrets", payload, MorphKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Morph_discovery_keeps_transcription_and_translation_rows_distinct()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.morphllm.com", "/v1/models"), (request.Host, request.Path));
            return FixtureHost.Json("""{"data":[{"id":"morph-transcribe"},{"id":"morph-transcribe-live"}]}""");
        });
        using var response = await host.GetAsync("/v1/models", MorphKey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var (id, tag) in new[] { ("morph-transcribe", "realtime"), ("morph-transcribe-live", "realtime"), ("morph-transcribe/translate", "translate") })
        {
            var row = Assert.Single(models, model => (string?)model?["id"] == $"morph/{id}");
            Assert.Equal("transcription", (string?)row!["type"]);
            Assert.Equal(tag, (string?)Assert.Single(row["tags"]!.AsArray()));
        }
    }

    [Fact]
    public async Task Discovery_combines_live_and_static_models_without_duplicates_or_unauthenticated_calls()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            return request.Host switch
            {
                "api.minimax.io" when request.Headers["Authorization"] == "Bearer minimax-fixture" =>
                    FixtureHost.Json("""{"data":[{"id":"MiniMax-M4","created":1795848530},{"id":"DeepSeek-Flash"},{"id":"MiniMax-M2.5"},{"id":"MiniMax-M3"},{"id":"speech-2.8-hd"},{"id":"image-01"}]}"""),
                "api.scaleway.ai" when request.Headers["Authorization"] == "Bearer scaleway-fixture" =>
                    FixtureHost.Json("""{"data":[{"id":"whisper-large-v3"},{"id":"qwen3-embedding-8b"},{"id":"qwen3-reranker"}]}"""),
                "api.morphllm.com" when request.Headers["Authorization"] == "Bearer morph-fixture" =>
                    FixtureHost.Json("""{"data":[{"id":"morph-v3-fast","owned_by":"Morph"}]}"""),
                _ => throw new InvalidOperationException($"Unexpected provider {request.Host}")
            };
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", MiniMaxKey, ScalewayKey, MorphKey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Equal("speech", Type("minimax/speech-2.8-hd"));
        Assert.Equal("image", Type("minimax/MiniMax-H3-Image"));
        Assert.Equal("image", Type("minimax/MiniMax-H3-Image-Highspeed"));
        Assert.Equal("video", Type("minimax/MiniMax-H3"));
        Assert.Equal("video", Type("minimax/MiniMax-H3-Max-Turbo"));
        Assert.Equal("transcription", Type("minimax/asr-1.0"));
        Assert.Equal("language", Type("minimax/MiniMax-M4"));
        Assert.Equal("language", Type("minimax/DeepSeek-Flash"));
        Assert.DoesNotContain(models, row => (string?)row?["id"] is "minimax/MiniMax-M2.5" or "minimax/MiniMax-M3" or "minimax/image-01" or "minimax/speech-2.6-hd");
        Assert.Equal("transcription", Type("scaleway/whisper-large-v3"));
        Assert.Equal("embedding", Type("scaleway/qwen3-embedding-8b"));
        Assert.Equal("reranking", Type("scaleway/qwen3-reranker"));
        Assert.Equal("Morph", (string?)Assert.Single(models, model => (string?)model?["id"] == "morph/morph-v3-fast")!["owned_by"]);
        Assert.Equal(3, host.Requests.Count);

        string? Type(string id) => (string?)Assert.Single(models, model => (string?)model?["id"] == id)!["type"];
    }

    [Theory]
    [InlineData("/v1/chat/completions", "messages", "/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", "messages", "/v1/chat/completions", true)]
    [InlineData("/v1/responses", "input", "/v1/responses", false)]
    [InlineData("/v1/responses", "input", "/v1/responses", true)]
    [InlineData("/v1/messages", "messages", "/anthropic/v1/messages", false)]
    [InlineData("/v1/messages", "messages", "/anthropic/v1/messages", true)]
    public async Task MiniMax_routes_native_text_and_keeps_raw_extensions(string route, string inputField, string upstreamPath, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.minimax.io", upstreamPath), (request.Host, request.Path));
            Assert.Equal("Bearer minimax-fixture", request.Headers["Authorization"]);
            if (route == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal("MiniMax-M4", (string?)request.Body!["model"]);
            Assert.Equal(9, (int?)request.Body["native_option"]!["nested"]![0]);
            Assert.False(request.Body.AsObject().ContainsKey("minimax"));
            Assert.Equal(stream, request.Stream);
            return FixtureHost.Reply(request with { Path = route });
        });
        var payload = new JsonObject
        {
            ["model"] = "minimax/MiniMax-M4", ["stream"] = stream,
            [inputField] = inputField == "input" ? JsonValue.Create("hi") : JsonNode.Parse("""[{"role":"user","content":"hi"}]"""),
            ["minimax"] = JsonNode.Parse("""{"model":"wrong","authorization":"wrong","native_option":{"nested":[9]}}""")
        };
        if (route == "/v1/messages") payload["max_tokens"] = 32;
        using var response = await host.PostAsync(route, payload.ToJsonString(), MiniMaxKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains(route == "/v1/messages" && stream ? "future_content" : "future_response", result);
    }

    [Theory]
    [InlineData("/v1/responses", """{"model":"morph/morph-v3-fast","input":"apply","morph":{"config":{"mode":"fast"}}}""", false)]
    [InlineData("/v1/messages", """{"model":"morph/morph-v3-fast","messages":[{"role":"user","content":"apply"}],"max_tokens":32,"stream":true,"morph":{"config":{"mode":"fast"}}}""", true)]
    [InlineData("/api/chat", """{"model":"morph/morph-v3-fast","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"apply"}]}],"providerMetadata":{"morph":{"config":{"mode":"fast"}}}}""", true)]
    public async Task Morph_bridges_existing_protocols_to_chat_with_native_options(string route, string payload, bool streaming)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.morphllm.com", "/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer morph-fixture", request.Headers["Authorization"]);
            Assert.Equal("morph-v3-fast", (string?)request.Body!["model"]);
            Assert.Equal("fast", (string?)request.Body["config"]!["mode"]);
            Assert.Equal(streaming, request.Stream);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync(route, payload, MorphKey);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
    }

    [Fact]
    public async Task Scaleway_rewrites_only_assistant_output_text_for_native_responses()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.scaleway.ai", "/v1/responses"), (request.Host, request.Path));
            var assistant = request.Body!["input"]![0]!["content"]![0]!;
            Assert.Equal("input_text", (string?)assistant["type"]);
            Assert.Equal("previous", (string?)assistant["text"]);
            Assert.True((bool?)request.Body["future"]!["value"]);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"scaleway/example","input":[{"role":"assistant","type":"message","content":[{"type":"output_text","text":"previous","annotations":[]}]}],
            "scaleway":{"future":{"value":true}},"stream":true}
            """, ScalewayKey);
        Assert.Contains("future_content", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Scaleway_embeddings_and_reranking_keep_native_options_and_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.scaleway.ai", request.Host);
            Assert.Equal("Bearer scaleway-fixture", request.Headers["Authorization"]);
            Assert.Equal("value", (string?)request.Body!["extra"]!["key"]);
            if (request.Path == "/v1/embeddings") return FixtureHost.Json("""
                {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.2]}],"model":"qwen3-embedding-8b","usage":{"total_tokens":3,"prompt_tokens":3},"trace":{"ids":[2]}}
                """);
            Assert.Equal("/v1/rerank", request.Path);
            Assert.Equal("original", (string?)request.Body["query"]);
            Assert.Equal(1, (int?)request.Body["top_n"]);
            return FixtureHost.Json("""{"id":"rank","results":[{"index":0,"relevance_score":0.1},{"index":1,"relevance_score":0.9}],"trace":{"ids":[3]}}""");
        });
        using var embed = await host.PostAsync("/v1/embeddings", """{"model":"scaleway/qwen3-embedding-8b","input":"one","scaleway":{"extra":{"key":"value"}}}""", ScalewayKey);
        Assert.Equal(0.2, (double?)JsonNode.Parse(await GatewayTests.Success(embed))!["data"]![0]!["embedding"]![0]);
        using var vercel = await host.PostAsync("/api/embeddings", """
            {"model":"scaleway/qwen3-embedding-8b","values":["one"],"providerOptions":{"scaleway":{"extra":{"key":"value"}}}}
            """, ScalewayKey);
        Assert.Equal(2, (int?)JsonNode.Parse(await GatewayTests.Success(vercel))!["response"]!["body"]!["trace"]!["ids"]![0]);
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"scaleway/qwen3-reranker","query":"original","topN":1,"documents":{"type":"text","values":["one","two"]},
            "providerOptions":{"scaleway":{"extra":{"key":"value"},"query":"replace","top_n":2}}}
            """, ScalewayKey);
        var result = JsonNode.Parse(await GatewayTests.Success(rank))!;
        Assert.Equal(1, (int?)Assert.Single(result["ranking"]!.AsArray())!["index"]);
        Assert.Equal(3, (int?)result["providerMetadata"]!["scaleway"]!["trace"]!["ids"]![0]);
    }

    [Fact]
    public async Task Scaleway_native_transcription_forwards_multipart_options_and_stream_events()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.scaleway.ai", "/v1/audio/transcriptions"), (request.Host, request.Path));
            Assert.Contains("whisper-large-v3", request.RawBody);
            Assert.Contains("sample.wav", request.RawBody);
            Assert.Contains("\"hints\":[\"one\"]", request.RawBody);
            Assert.DoesNotContain("providerOptions", request.RawBody);
            return FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello","native":{"confidence":0.91}}""",
                """{"type":"transcript.text.done","text":"hello"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("scaleway/whisper-large-v3"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"scaleway":{"future":{"hints":["one"]},"model":"wrong"}}"""), "providerOptions");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "sample.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, ScalewayKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.done", result);
        Assert.Contains("confidence", result);
    }

    [Fact]
    public async Task MiniMax_image_edit_streams_multiple_results_and_keeps_completion_metadata()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.minimax.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };
            }
            Assert.Equal(("api.minimax.io", "/v1/images/edits"), (request.Host, request.Path));
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body!["images"]![0]!["image_url"]);
            Assert.Equal("mm_file://second", (string?)request.Body["images"]![1]!["image_url"]);
            Assert.Equal("1600x900", (string?)request.Body["size"]);
            Assert.True((bool?)request.Body["stream"]);
            Assert.Equal(77, (int?)request.Body["output_compression"]);
            return FixtureHost.Sse("""{"type":"image_edit.partial_failed","image_index":1,"message":"one rejected"}""",
                """{"type":"image_edit.partial_succeeded","image_index":0,"url":"https://assets.minimax.example/out.png?sig=private","size":"1600x900","output_format":"png"}""",
                """{"type":"image_edit.completed","request_id":"image-job","usage":{"generated_images":1}}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"minimax/MiniMax-H3-Image","prompt":"edit","size":"1600x900","n":2,"stream":true,
            "images":[{"image_url":"data:image/png;base64,AQID"},{"image_url":"mm_file://second"}],
            "providerOptions":{"minimax":{"output_compression":77}}}
            """, MiniMaxKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", result);
        Assert.Contains("AQID", result);
        Assert.Contains("image_edit.partial_image", result);
        Assert.Contains("one rejected", result);
        Assert.Contains("image-job", result);
        Assert.DoesNotContain("sig=private", result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MiniMax_decodes_hex_speech_for_batch_and_streaming(bool streaming)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.minimax.io", "/v1/t2a_v2"), (request.Host, request.Path));
            Assert.Equal(streaming, (bool?)request.Body!["stream"]);
            Assert.Equal("hex", (string?)request.Body["output_format"]);
            Assert.Equal("speaker", (string?)request.Body["voice_setting"]!["voice_id"]);
            Assert.Equal("custom", (string?)request.Body["voice_setting"]!["future"]!["value"]);
            return streaming ? FixtureHost.Sse("""{"data":{"audio":"0102","status":1}}""", """{"data":{"audio":"03","status":2},"extra_info":{"usage_characters":2}}""")
                : FixtureHost.Json("""{"data":{"audio":"010203"},"extra_info":{"usage_characters":2,"usage_voice_count":1,"trace":{"id":"native-speech"}}}""");
        });
        if (streaming)
        {
            using var stream = await host.PostAsync("/v1/audio/speech", """
                {"model":"minimax/speech-2.8-hd","input":"hi","stream_format":"sse",
                "minimax":{"voice_setting":{"voice_id":"speaker","future":{"value":"custom"}}}}
                """, MiniMaxKey);
            var body = await GatewayTests.Success(stream);
            Assert.Contains("AQI=", body);
            Assert.Contains("speech.audio.done", body);
        }
        else
        {
            using var batch = await host.PostAsync("/api/speech", """
                {"model":"minimax/speech-2.8-hd","text":"hi",
                "providerOptions":{"minimax":{"voice_setting":{"voice_id":"speaker","future":{"value":"custom"}}}}}
                """, MiniMaxKey);
            var body = JsonNode.Parse(await GatewayTests.Success(batch))!;
            Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
            Assert.Equal("native-speech", (string?)body["providerMetadata"]!["minimax"]!["extra_info"]!["trace"]!["id"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"usage_characters":2,"usage_voice_count":1}"""), body["usage"]));
            Assert.True(JsonNode.DeepEquals(Assert.Single(host.Requests).Body, body["request"]!["body"]));
            Assert.Null(body["response"]!["body"]!["data"]!["audio"]);
        }
    }

    [Theory]
    [InlineData("MiniMax-H3", "480P", true, "0.19")]
    [InlineData("MiniMax-H3-Highspeed", "768P", false, "0.30")]
    [InlineData("MiniMax-H3-Lite", "480P", false, "0.125")]
    [InlineData("MiniMax-H3-Max", "1080P", false, "0.80")]
    [InlineData("MiniMax-H3-Max-Turbo", "768P", true, "0.20")]
    [InlineData("MiniMax-H3-MG", "2K", false, "0.50")]
    [InlineData("MiniMax-H3-NC", "480P", false, "0.110")]
    public async Task MiniMax_video_starts_polls_and_downloads_without_leaking_credentials(string model, string resolution, bool flat, string price)
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.minimax.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } };
            }
            Assert.Equal("api.minimax.io", request.Host);
            Assert.Equal("Bearer minimax-fixture", request.Headers["Authorization"]);
            if (request.Path == "/v2/video_generation")
            {
                Assert.Equal(model, (string?)request.Body!["model"]);
                Assert.Equal("keep", (string?)request.Body["options"]!["value"]);
                Assert.Equal("adaptive", (string?)request.Body["ratio"]);
                Assert.Equal("last_frame", (string?)request.Body["content"]![1]!["role"]);
                Assert.Equal(resolution, (string?)request.Body["resolution"]);
                Assert.False((bool?)request.Body["generate_audio"]);
                return FixtureHost.Json("""{"task_id":"job","trace":{"id":42}}""");
            }
            Assert.Equal("/v2/query/video_generation/job", request.Path);
            var pending = Interlocked.Increment(ref polls) == 1;
            var task = pending ? """{"status":"running","trace":{"stage":1}}"""
                : $$$"""{"status":"succeeded","resolution":"{{{resolution}}}","content":{"url":"https://assets.minimax.example/video.mp4?sig=private"},"usage":{"input_seconds":0,"output_seconds":5,"input_image_count":1}}""";
            return FixtureHost.Json(flat ? task : "{\"task\":" + task + "}");
        });
        using var started = await host.PostAsync("/api/videos", $$$$$"""
            {"model":"minimax/{{{{{model}}}}}","prompt":"animate","resolution":"{{{{{resolution}}}}}","generateAudio":false,
            "frameImages":[{"frameType":"last","image":{"data":"AQID","mediaType":"image/png"}}],
            "providerOptions":{"minimax":{"model":"wrong","options":{"value":"keep"}}}}
            """, MiniMaxKey);
        var operation = (string?)JsonNode.Parse(await GatewayTests.Success(started))!["operation"];
        Assert.StartsWith("minimax/", operation);
        using var pending = await host.GetAsync($"/api/videos/{operation}", MiniMaxKey);
        var pendingBody = await GatewayTests.Success(pending);
        Assert.Contains("pending", pendingBody);
        Assert.Contains("stage", pendingBody);
        using var completed = await host.GetAsync($"/api/videos/{operation}", MiniMaxKey);
        var body = await GatewayTests.Success(completed);
        Assert.Equal("AQID", (string?)JsonNode.Parse(body)!["videos"]![0]!["data"]);
        Assert.DoesNotContain("sig=private", body);
        Assert.Equal(decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture), (decimal?)JsonNode.Parse(body)!["providerMetadata"]!["gateway"]!["cost"]);
    }
}
