using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class DuudlagaSiemaVoiceLabTests
{
    private static readonly (string, string) Duudlaga = ("X-Duudlaga-Key", "dk_live_fixture"),
        Siema = ("X-Siema_ai-Key", "sk-siema-fixture"), VoiceLab = ("X-VoiceLab-Key", "vlk_fixture");
    private sealed class JobClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handle) => FixtureHost.StartAsync(handle,
        services => services.AddDuudlaga().AddSiemaAI().AddVoiceLab().AddSingleton<TimeProvider>(new JobClock()),
        additionalHttpClients: ["duudlaga", "siema_ai", "voicelab", "voicelab-assets"]);
    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, json);
        return JsonNode.Parse(json)!;
    }

    [Fact]
    public async Task Discovery_preserves_capabilities_and_paginates_authorized_voices()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Json("""{"data":[{"id":"vendor/model","capabilities":["chat","tools","decisions","embeddings"],"context_length":8192,"max_output_tokens":512}]}"""),
            "/v1/tts/languages" => Json("""{"models":[{"id":"lison-v2","languages":["en"]}]}"""),
            "/v1/voices?language=en&model_id=lison-v2&page_size=100&page=1" => Json("""{"data":[],"pagination":{"has_next":true,"next_page":3}}"""),
            "/v1/voices?language=en&model_id=lison-v2&page_size=100&page=3" => Json("""{"data":[{"id":"voice_A","display_name":"Ann","language":"en","audio_url":"https://preview.example/signed"}],"pagination":{"has_next":false}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Siema, VoiceLab, Duudlaga);
        var data = (await Read(response))["data"]!.AsArray();
        Assert.Contains(data, x => (string?)x!["id"] == "duudlaga/duudlaga-stt-1" && x["tags"]!.ToJsonString().Contains("realtime"));
        Assert.Equal(new[] { "decision", "embedding", "language" }, data.Where(x => (string?)x!["id"] == "siema_ai/vendor/model").Select(x => (string)x!["type"]!).Order());
        Assert.Contains(data, x => (string?)x!["id"] == "voicelab/lison-v2/en/voice_A");
        Assert.DoesNotContain("signed", data.ToJsonString());
    }

    [Fact]
    public async Task Duudlaga_file_and_ephemeral_socket_have_separate_wire_contracts()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer dk_live_fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/stt/stream/token") return Json("""{"token":"dst_fixture.test","expires_at":"2090-01-01T00:00:00Z","expires_in":600}""");
            Assert.Equal("/v1/stt/transcriptions", r.Path);
            Assert.Contains("multipart/form-data", r.ContentType);
            Assert.Contains("mn-MN,en-US", r.RawBody);
            Assert.DoesNotContain("model", r.RawBody);
            return Json("""{"text":"hello","duration_seconds":1.25,"model":"duudlaga-stt-1"}""");
        });
        using var form = new MultipartFormDataContent { { new StringContent("duudlaga/duudlaga-stt-1"), "model" },
            { new StringContent("mn-MN,en-US"), "languages" }, { new ByteArrayContent([1, 2]), "file", "clip.wav" } };
        using var file = await host.PostFormAsync("/v1/audio/transcriptions", form, Duudlaga);
        Assert.Equal("hello", (string?)(await Read(file))["text"]);
        using var token = await host.PostAsync("/api/realtime/token/duudlaga/duudlaga-stt-1", "{}", Duudlaga);
        Assert.Equal("dst_fixture.test", (string?)(await Read(token))["token"]);
        Assert.True(token.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Siema_stream_preserves_native_reasoning_tools_schema_and_final_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("vendor/model", (string?)r.Body!["model"]);
            Assert.True((bool?)r.Body["stream_options"]!["include_usage"]);
            Assert.Equal("none", (string?)r.Body["reasoning_effort"]);
            Assert.Equal("json_object", (string?)r.Body["response_format"]!["type"]);
            Assert.Equal("lookup", (string?)r.Body["tools"]![0]!["function"]!["name"]);
            return Sse("""{"id":"c","model":"vendor/model","choices":[{"index":0,"delta":{"reasoning":"analysis"}}]}""",
                """{"id":"c","model":"vendor/model","choices":[{"index":0,"delta":{"content":"{}"},"finish_reason":"stop"}]}""",
                """{"id":"c","model":"vendor/model","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":4,"total_tokens":16,"cost_micro_pln":3135}}""", "[DONE]");
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"siema_ai/vendor/model","stream":true,"stream_options":{"include_usage":true},"reasoning_effort":"none",
             "messages":[{"role":"user","content":"test"}],"response_format":{"type":"json_object"},
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """, Siema);
        await GatewayTests.Success(response);
        var events = await response.Content.ReadAsStringAsync();
        Assert.Contains("analysis", events); Assert.Contains("cost_micro_pln", events); Assert.Contains("[DONE]", events);
    }

    [Fact]
    public async Task Siema_in_band_failure_is_not_followed_by_done_or_an_estimate()
    {
        await using var host = await Start(_ => Sse("""{"id":"c","model":"org/model","choices":[{"index":0,"delta":{"content":"partial"}}]}""",
            """{"error":{"code":"upstream_timeout","type":"upstream_error","message":"timed out"}}"""));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"siema_ai/org/model","stream":true,"messages":[{"role":"user","content":"hello"}]}""", Siema);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("upstream_timeout", wire); Assert.DoesNotContain("[DONE]", wire); Assert.DoesNotContain("cost", wire);
    }

    [Fact]
    public async Task Pending_job_is_bounded_and_never_deleted_or_resubmitted_after_acceptance()
    {
        var posts = 0;
        var polls = 0;
        var deletes = 0;
        string? key = null, bytes = null;
        await using var host = await Start(r =>
        {
            if (r.Method == "DELETE") { deletes++; return new(HttpStatusCode.NoContent); }
            if (r.Method == "POST")
            {
                if (++posts == 1)
                {
                    key = r.Headers["Idempotency-Key"]; bytes = r.RawBody;
                    return Json("""{"error":{"code":"idempotency_in_progress","message":"Still uploading"}}""", HttpStatusCode.Conflict);
                }
                Assert.Equal(key, r.Headers["Idempotency-Key"]); Assert.Equal(bytes, r.RawBody);
                return Json("""{"id":"stt_busy","status":"queued"}""", HttpStatusCode.Accepted);
            }
            polls++;
            var result = Json("""{"id":"stt_busy","status":"running","error":{"code":"old_attempt"}}""");
            result.Headers.Add("Retry-After", "900");
            return result;
        });
        using var form = new MultipartFormDataContent { { new StringContent("voicelab/stt"), "model" }, { new ByteArrayContent([1, 2]), "file", "clip.wav" } };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, VoiceLab);
        Assert.False(response.IsSuccessStatusCode); Assert.Equal(2, posts); Assert.InRange(polls, 2, 150); Assert.Equal(0, deletes);
    }

    [Fact]
    public async Task Cached_wav_cannot_be_assumed_to_be_a_new_generation()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("POST", r.Method); Assert.True((bool?)r.Body!["use_cache"]);
            var wav = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) { Headers = { ContentType = new("audio/wav") } } };
            wav.Headers.Add("X-VoiceLab-Generation-ID", "gen_cached"); return wav;
        });
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"voicelab/lison/en/voice_A","input":"test","use_cache":true}""", VoiceLab);
        await GatewayTests.Success(response); Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Siema_reported_cost_includes_zero_and_decisions_preserve_legend()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/embeddings" => Json("""{"model":"org/model","data":[{"index":0,"embedding":[0.75]}],"usage":{"prompt_tokens":1,"total_tokens":1,"cost_micro_pln":0}}"""),
            "/v1/systemone" when (string?)r.Body!["questions"]!["level"]!["criteria"]![1] == "urgent" => Json("""
                {"model":"org/model","answers":{"level":{"type":"score","score":0.75,"confidence":0.5,"legend":{"0":"low","1":"urgent"},"probabilities":{"0":0.25,"1":0.75}}},
                 "usage":{"input_tokens":412,"output_tokens":2,"cost_micro_pln":3135}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var vectors = await host.PostAsync("/api/embeddings", """{"model":"siema_ai/org/model","values":["hello"]}""", Siema);
        Assert.Equal(0m, (decimal?)(await Read(vectors))["providerMetadata"]?["gateway"]?["cost"]);
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"siema_ai/org/model","state":[{"type":"text","text":"test"}],"questions":{"level":{"type":"score","instructions":"Rate","criteria":["low","urgent"]}}}
            """, Siema);
        var metadata = (await Read(response))["providerMetadata"]!;
        Assert.Equal(0.003135m, (decimal?)metadata["gateway"]?["cost"]);
        Assert.Equal("urgent", (string?)metadata["siema_ai"]!["answers"]!["level"]!["legend"]!["1"]);
        Assert.DoesNotContain("currency", metadata.ToJsonString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task VoiceLab_only_deletes_new_transcriptions(bool replay, bool dedupe)
    {
        const string result = """{"id":"stt_1","status":"completed","transcript":"Hi","language":"en","duration_ms":1200,"audio_url":"https://private.example/signed","segments":[{"text":"Hi","speaker":"speaker_1","start_ms":120,"end_ms":800,"words":[{"text":"Hi","start_ms":121,"end_ms":799}]}]}""";
        var deletes = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "DELETE") { deletes++; return new(HttpStatusCode.NoContent); }
            if (r.Method == "GET") { Assert.Equal("/v1/stt/transcriptions/stt_1", r.Path); return Json(result); }
            Assert.True(Guid.TryParseExact(r.Headers["Idempotency-Key"], "D", out _));
            Assert.Contains("include_speakers", r.RawBody); Assert.DoesNotContain("model", r.RawBody);
            var response = dedupe ? Json(result) : Json(replay ? """{"id":"stt_1","status":"completed"}""" : """{"id":"stt_1","status":"queued"}""", HttpStatusCode.Accepted);
            if (replay) response.Headers.Add("Idempotent-Replayed", "true");
            return response;
        });
        using var form = new MultipartFormDataContent { { new StringContent("voicelab/stt"), "model" }, { new StringContent("true"), "include_speakers" },
            { new StringContent("verbose_json"), "response_format" }, { new ByteArrayContent([1, 2]), "file", "clip.wav" } };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, VoiceLab);
        var data = await Read(response);
        Assert.Equal(0.121, (double?)data["words"]![0]!["start"]);
        Assert.Equal("speaker_1", (string?)data["segments"]![0]!["speaker"]);
        Assert.DoesNotContain("signed", data.ToJsonString()); Assert.Equal(replay ? 0 : 1, deletes);
    }

    [Fact]
    public async Task Composition_polls_once_and_downloads_without_authorization()
    {
        var deletes = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "DELETE") { deletes++; return new(HttpStatusCode.NoContent); }
            if (r.Host == "media.example.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new("audio/wav") } } };
            }
            if (r.Method == "GET") return Json("""{"id":"gen_1","status":"completed","audio_url":"https://media.example.com/clip.wav?signature=test"}""");
            Assert.Equal("purchase.0001", r.Headers["Idempotency-Key"]);
            Assert.Null(r.Body!["text"]); Assert.Null(r.Body["voice_id"]); Assert.Equal(2, r.Body["segments"]!.AsArray().Count);
            return Json("""{"id":"gen_1","status":"queued","status_url":"/v1/tts/generations/gen_1"}""", HttpStatusCode.Accepted);
        });
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"voicelab/lison","language":"en","segments":[{"voice_id":"voice_A","text":"Hello"},{"voice_id":"voice_B","text":"Hi"}]}
            """, VoiceLab, ("Idempotency-Key", "purchase.0001"));
        await GatewayTests.Success(response);
        Assert.Equal(4, (await response.Content.ReadAsByteArrayAsync()).Length); Assert.Equal(1, deletes);
    }

    [Fact]
    public async Task VoiceLab_sse_emits_ordered_pcm_and_preserves_replayed_generation()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("POST", r.Method); Assert.True((bool?)r.Body!["stream"]);
            const string frames = "event: generation\ndata: {\"id\":\"gen_1\",\"format\":\"pcm_s16le\",\"sample_rate\":24000,\"channels\":1}\n\n: ping\n\nevent: audio.delta\ndata: {\"sequence\":0,\"audio_base64\":\"AQI=\"}\n\nevent: completed\ndata: {\"id\":\"gen_1\"}\n\n";
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
            result.Headers.Add("Idempotent-Replayed", "true"); return result;
        });
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"voicelab/lison-v2/en/voice_A","input":"test","stream_format":"sse"}""", VoiceLab);
        await GatewayTests.Success(response); Assert.Contains("AQI=", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("stt", "stt", "stt/stream")]
    [InlineData("lison-v2/en/voice_A", "tts", "tts/stream")]
    [InlineData("lison-v2-live", "agent-live", "agents/live")]
    public async Task VoiceLab_tickets_are_service_bound(string route, string service, string path)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/ticket", r.Path); Assert.Equal(2, r.Body!.AsObject().Count);
            Assert.Equal(service, (string?)r.Body["service"]); Assert.Equal("websocket", (string?)r.Body["transport"]);
            return Json($$"""{"ticket":"temporary","service":"{{service}}","transport":"websocket","expires_at":"2090-01-01T00:00:00Z","websocket_url":"wss://api.voicelab.uz/v1/{{path}}"}""", HttpStatusCode.Created);
        });
        using var response = await host.PostAsync("/api/realtime/token/voicelab/" + route, "{}", VoiceLab);
        var data = await Read(response);
        Assert.Equal("temporary", (string?)data["token"]); Assert.DoesNotContain("vlk_", data.ToJsonString());
    }

    [Fact]
    public async Task Siema_compatibility_chat_keeps_reasoning_separate_and_prices_the_usage_only_chunk()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json("""{"data":[{"id":"vendor/model","capabilities":["chat"]}]}""");
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("none", (string?)r.Body!["reasoning_effort"]);
            Assert.True((bool?)r.Body["stream_options"]!["include_usage"]);
            return Sse("""{"id":"c","model":"vendor/model","choices":[{"index":0,"delta":{"reasoning":"thought"}}]}""",
                """{"id":"c","model":"vendor/model","choices":[{"index":0,"delta":{"content":"answer"},"finish_reason":"stop"}]}""",
                """{"id":"c","model":"vendor/model","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12,"cost_micro_pln":3135}}""", "[DONE]");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"siema_ai/vendor/model","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"test"}]}],
             "providerMetadata":{"siema_ai":{"reasoning_effort":"none"}}}
            """, Siema);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("reasoning-delta", wire); Assert.Contains("thought", wire); Assert.Contains("answer", wire);
        Assert.Contains("0.003135", wire); Assert.DoesNotContain("currency", wire);
    }

    [Theory]
    [InlineData("duudlaga/duudlaga-stt-1")]
    [InlineData("voicelab/stt")]
    public async Task File_chat_uses_existing_audio_tools(string model)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/stt/transcriptions" => Json("""{"text":"Transcribed clip","duration_seconds":1.25}"""),
            "/v1/stt" => Json("""{"id":"stt_2","status":"completed","transcript":"Transcribed clip","language":"en","duration_ms":1250}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[
             {"type":"file","filename":"clip.wav","mediaType":"audio/wav","url":"data:audio/wav;base64,YWJjZGVmZ2g="}]}]}
            """, model.StartsWith("duudlaga") ? Duudlaga : VoiceLab);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcribe_audio", wire); Assert.Contains("Transcribed clip", wire);
    }

    [Fact]
    public async Task VoiceLab_pending_sse_downloads_only_the_missing_audio_tail()
    {
        var posts = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "DELETE") return new(HttpStatusCode.NoContent);
            if (r.Host == "media.example.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                byte[] wav = [.. "RIFF"u8, 16,0,0,0, .. "WAVEdata"u8, 4,0,0,0, 1,2,3,4];
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(wav) { Headers = { ContentType = new("audio/wav") } } };
            }
            if (r.Method == "GET") return Json("""{"id":"gen_1","status":"completed","audio_url":"https://media.example.com/result.wav"}""");
            posts++;
            const string frames = """
                event: generation
                data: {"id":"gen_1","format":"pcm_s16le","sample_rate":24000,"channels":1}

                event: audio.delta
                data: {"sequence":0,"audio_base64":"AQI="}

                event: pending
                data: {"id":"gen_1","status_url":"/v1/tts/generations/gen_1"}


                """;
            return new(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
        });
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"voicelab/lison-v2/en/voice_A","input":"test","stream_format":"sse"}""", VoiceLab);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(1, posts); Assert.Contains("AQI=", wire); Assert.Contains("AwQ=", wire); Assert.DoesNotContain("AQIDBA==", wire);
    }

    [Fact]
    public async Task Sado_brokers_only_ice_and_sdp()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer vlk_fixture", r.Headers["Authorization"]); Assert.False(r.Headers.ContainsKey("Origin"));
            if (r.Path == "/v1/stt/rtc/ice") return Json("""{"iceServers":[{"urls":["turn:turn.example:3478"],"username":"a","credential":"temporary"}],"iceTransportPolicy":"relay"}""");
            Assert.Equal("/v1/stt/rtc/offer", r.Path); Assert.Null(r.Body!["model"]); Assert.Equal("offer", (string?)r.Body["type"]);
            return Json("""{"type":"answer","sdp":"v=0 answer"}""");
        });
        using var ice = await host.PostAsync("/api/realtime/token/voicelab/sado-v2-live", "{}", VoiceLab);
        Assert.True(ice.Headers.CacheControl?.NoStore); Assert.Null((await Read(ice))["token"]);
        using var offer = await host.PostAsync("/api/realtime/session/voicelab/sado-v2-live", """{"sdp":"v=0 offer"}""", VoiceLab);
        var answer = await Read(offer);
        Assert.Equal("v=0 answer", (string?)answer["sdp"]); Assert.True(Guid.TryParse((string?)answer["sessionId"], out _));
    }
}
