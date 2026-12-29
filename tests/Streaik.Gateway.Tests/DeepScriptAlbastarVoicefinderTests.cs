using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class DeepScriptAlbastarVoicefinderTests
{
    private static readonly (string, string) Deep = ("X-DeepScript-Key", "ds_live_fixture"),
        Alba = ("X-Albastar-Key", "abk_fixture"), Voice = ("X-Voicefinder-Key", "vf_fixture");
    private const string Upload = """{"data":{"id":"f3a1c5b2-9c0e-4a1d-9f4f-7e0e8e6e6c11","status":"queued"}}""";
    private const string Detail = "/v1/transcriptions/f3a1c5b2-9c0e-4a1d-9f4f-7e0e8e6e6c11";
    private const string FileRequest = """{"model":"deepscript/premium_jade","audio":"AQID","mediaType":"audio/wav","providerOptions":{"deepscript":{"vocabulary":["Aliru"],"min_speakers":2,"max_speakers":4}}}""";
    private static readonly byte[] Bytes = [0x52, 0x49, 0x46, 0x46, 0, 0xff, 0x80, 0x43, 0x32, 0x50, 0x41];

    [Fact]
    public async Task Discovery_uses_independent_scopes_and_only_supported_models()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.albastov.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"auto"},{"id":"qwen3.8-27b","context_length":150000,"facts":{"name":"Qwen"}}]}"""),
            ("api.albastov.com", "/v1/media/models") => FixtureHost.Json("""
                {"models":[{"kind":"speech","id":"kokoro","params":{"voice":{"values":["af_heart","af_heart"]}}},
                 {"kind":"speech","id":"chatterbox"},{"kind":"voice_extract","id":"extract"},{"kind":"transcription","id":"parakeet"},
                 {"kind":"image","id":"zimage-turbo"},{"kind":"video","id":"ltx-2.3"}]}
                """),
            ("api.albastov.com", "/v1/music/models") => FixtureHost.Json("""{"models":[{"id":"ace","label":"ACE-Step"},{"id":"yue2"}]}"""),
            ("api.voicefinder.io", "/v1/models") => FixtureHost.Json("""{"models":[{"model_id":"voyager-1","can_do_text_to_speech":true}]}"""),
            ("api.voicefinder.io", "/v1/voices") => FixtureHost.Json("""{"voices":[{"voice_id":"one","name":"Carmen","languages":["es","ca"],"styles":[{"name":"Corporate","style_id":"style1"}]}],"has_more":true,"next_page_token":"A / B"}"""),
            ("api.voicefinder.io", "/v1/voices?next_page_token=A%20%2F%20B") => FixtureHost.Json("""{"voices":[{"voice_id":"one"},{"voice_id":"two"},{"voice_id":"private","category":"cloned"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Alba, Deep, Voice);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        foreach (var id in new[] { "deepscript/standard", "deepscript/premium", "deepscript/premium_jade", "albastar/parakeet" })
            Assert.Equal("transcription", (string?)models[id]!["type"]);
        foreach (var id in new[] { "voicefinder/voyager-1", "voicefinder/voyager-1/one", "voicefinder/voyager-1/two", "albastar/kokoro/af_heart", "albastar/ace", "albastar/yue2" })
            Assert.Equal("speech", (string?)models[id]!["type"]);
        Assert.Contains("style1", models["voicefinder/voyager-1/one"]!["description"]!.ToString());
        Assert.Equal("video", (string?)models["albastar/ltx-2.3"]!["type"]);
        Assert.Equal("image", (string?)models["albastar/zimage-turbo"]!["type"]);
        Assert.Equal(150000, (int?)models["albastar/qwen3.8-27b"]!["context_window"]);
        Assert.DoesNotContain("albastar/chatterbox", models.Keys);
        Assert.DoesNotContain("voicefinder/voyager-1/private", models.Keys);
        Assert.DoesNotContain(models.Values, m => m?["tags"]?.ToString().Contains("realtime") == true);
        Assert.All(host.Requests.Where(r => r.Host == "api.voicefinder.io"), r => Assert.Equal(Voice.Item2, r.Headers["x-api-key"]));
        Assert.False(Assert.Single(host.Requests, r => r.Path == "/v1/music/models").Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Discovery_does_not_require_llm_scope_for_media()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"error":{"code":"insufficient_scope","message":"Missing llm scope"}}""", HttpStatusCode.Forbidden),
            "/v1/media/models" => FixtureHost.Json("""{"models":[{"id":"parakeet","kind":"transcription"}]}"""),
            "/v1/music/models" => FixtureHost.Json("""{"models":[]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Alba);
        Assert.Contains("albastar/parakeet", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task DeepScript_text_only_and_problem_details_are_supported()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/transcriptions" when r.RawBody!.Contains("premium_jade") => FixtureHost.Json(Upload),
            Detail + "/status" => FixtureHost.Json("""{"data":{"status":"completed"}}"""),
            Detail => FixtureHost.Json("""{"data":{"status":"completed","resultText":"Hello","resultJson":null}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent(
                """{"type":"https://deepscript.com/errors/invalid-speaker-hint","title":"Invalid","detail":"Conflicting hints","status":422}""", Encoding.UTF8, "application/problem+json") }
        });
        using var reply = await host.PostAsync("/api/transcriptions", FileRequest, Deep);
        var result = await Read(reply);
        Assert.Equal("Hello", (string?)result["text"]);
        Assert.Null(result["words"]);
        Assert.Null(result["usage"]);
        using var failed = await host.PostAsync("/api/transcriptions", FileRequest.Replace("premium_jade", "standard"), Deep);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.Contains("Conflicting hints", await failed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DeepScript_polls_lightweight_status_then_reads_detail_once()
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/v1/transcriptions" => FixtureHost.Json(Upload, HttpStatusCode.Accepted),
            Detail + "/status" => FixtureHost.Json(++polls == 1 ? """{"data":{"status":"processing"}}""" : """{"data":{"status":"completed"}}"""),
            Detail => FixtureHost.Json("""
                {"data":{"status":"completed","resultText":"Hello there","detectedLanguage":"en","duration":1.75,"cost":0.32,"speakerCount":2,"wordCount":2,
                 "resultJson":{"words":[{"word":"Hello","start":0.1,"end":0.8,"speaker":"SPEAKER_00"},{"word":"there","start":1,"end":1.5,"speaker":null}]}}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", FileRequest, Deep);
        var body = await Read(response);
        Assert.Equal("Hello there", (string?)body["text"]);
        Assert.Equal("en", (string?)body["language"]);
        Assert.Equal(0.1, (double?)body["words"]![0]!["startSecond"]);
        Assert.Equal("SPEAKER_00", (string?)body["providerMetadata"]!["deepscript"]!["resultJson"]!["words"]![0]!["speaker"]);
        Assert.Equal(2, (int?)body["usage"]!["speakerCount"]);
        Assert.Null(body["usage"]!["cost"]);
        Assert.Null(body["providerMetadata"]!["gateway"]);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Deep.Item2, r.Headers["Authorization"]));
        var form = Assert.Single(host.Requests, r => r.Method == "POST").RawBody;
        foreach (var field in new[] { "premium_jade", "[\"Aliru\"]", "min_speakers", "max_speakers" }) Assert.Contains(field, form);
    }

    [Fact]
    public async Task DeepScript_terminal_failure_uses_detail_and_stops()
    {
        await using var host = await Start(r => FixtureHost.Json(r.Path switch
        {
            "/v1/transcriptions" => Upload,
            Detail + "/status" => """{"data":{"status":"failed"}}""",
            Detail => """{"data":{"status":"failed","errorMessage":"No spoken audio"}}""",
            _ => throw new InvalidOperationException()
        }));
        using var response = await host.PostAsync("/api/transcriptions", FileRequest, Deep);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("No spoken audio", await response.Content.ReadAsStringAsync());
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task DeepScript_cancellation_interrupts_pending_poll()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/transcriptions") return FixtureHost.Json(Upload);
            pending.TrySetResult();
            return FixtureHost.Json("""{"data":{"status":"queued"}}""");
        });
        using var cancel = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transcriptions") { Content = new StringContent(FileRequest, Encoding.UTF8, "application/json") };
        request.Headers.Add(Deep.Item1, Deep.Item2);
        var running = host.Client.SendAsync(request, cancel.Token);
        await pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/speech")]
    [InlineData("/v1/audio/speech")]
    [InlineData("/api/chat")]
    public async Task Voicefinder_keeps_the_marked_file_and_actual_format(string route)
    {
        var writer = new Receipts();
        await using var host = await Start(_ =>
        {
            var response = Binary("audio/wav");
            response.Headers.Add("x-character-count", "27");
            response.Headers.Add("x-c2pa-signed", "true");
            response.Headers.Add("x-watermarked", "true");
            response.Headers.Add("x-direction-warning", "fallback");
            return response;
        }, writer);
        using var reply = await host.PostAsync(route, route switch
        {
            "/api/speech" => """{"model":"voicefinder/voyager-1/one","text":"[upbeat] Hello","outputFormat":"mp3","speed":1.1,"providerOptions":{"voicefinder":{"style_id":"read","natural_direction":false}}}""",
            "/api/chat" => """{"model":"voicefinder/voyager-1","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"[upbeat] Hello"}]}],"providerMetadata":{"voicefinder":{"voice":"one"}}}""",
            _ => """{"model":"voicefinder/voyager-1","voice":"one","input":"[upbeat] Hello","response_format":"mp3"}"""
        }, Voice);
        if (route == "/v1/audio/speech")
        {
            Assert.Equal(Bytes, await reply.Content.ReadAsByteArrayAsync());
            Assert.Equal("audio/wav", reply.Content.Headers.ContentType?.MediaType);
            Assert.Equal("true", reply.Headers.GetValues("x-c2pa-signed").Single());
        }
        else if (route == "/api/chat") Assert.Contains(Convert.ToBase64String(Bytes), await GatewayTests.Success(reply));
        else
        {
            var result = await Read(reply);
            Assert.Equal("wav", (string?)result["audio"]!["format"]);
            Assert.Equal(Bytes, Convert.FromBase64String((string)result["audio"]!["base64"]!));
            Assert.Equal("true", (string?)result["providerMetadata"]!["voicefinder"]!["headers"]!["x-c2pa-signed"]);
            Assert.Equal(27, (int?)result["usage"]!["character_count"]);
        }
        var call = Assert.Single(host.Requests);
        Assert.Equal("/v1/text-to-speech/one", call.Path);
        Assert.Equal("[upbeat] Hello", (string?)call.Body!["text"]);
        if (route == "/api/speech")
        {
            Assert.Equal(1.1, (double?)call.Body["voice_settings"]!["speed"]);
            Assert.False((bool)call.Body["natural_direction"]!);
        }
        var receipt = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(receipt.Cost);
        Assert.Equal(27, receipt.Usage.GetProperty("character_count").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Albastar_chat_preserves_options_and_usage(bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var reply = await host.PostAsync("/v1/chat/completions", """
            {"model":"albastar/auto","messages":[{"role":"user","content":"Hi"}],"stream":STREAM,
             "providerOptions":{"albastar":{"chat_template_kwargs":{"enable_thinking":false},"requirements":{"tools":true},"priority":"low"}}}
            """.Replace("STREAM", stream ? "true" : "false"), Alba);
        var output = await GatewayTests.Success(reply);
        Assert.Contains("hello", output);
        var call = Assert.Single(host.Requests);
        Assert.Equal("Bearer " + Alba.Item2, call.Headers["Authorization"]);
        Assert.False((bool)call.Body!["chat_template_kwargs"]!["enable_thinking"]!);
        Assert.True((bool)call.Body["requirements"]!["tools"]!);
        Assert.Equal(stream, call.Stream);
    }

    [Fact]
    public async Task Albastar_stream_preserves_reasoning_tool_fragments_and_final_usage()
    {
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"id":"c","object":"chat.completion.chunk","model":"qwen3.8-27b","created":1,"choices":[{"index":0,"delta":{"role":"assistant","reasoning":"consider"}}]}""",
            """{"id":"c","object":"chat.completion.chunk","model":"qwen3.8-27b","created":1,"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{"}}]}}]}""",
            """{"id":"c","object":"chat.completion.chunk","model":"qwen3.8-27b","created":1,"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"}}]},"finish_reason":"tool_calls"}]}""",
            """{"id":"c","object":"chat.completion.chunk","model":"qwen3.8-27b","created":1,"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":9,"total_tokens":21,"completion_tokens_details":{"reasoning_tokens":5}}}""", "[DONE]"));
        using var reply = await host.PostAsync("/v1/chat/completions", """{"model":"albastar/auto","messages":[{"role":"user","content":"Hi"}],"stream":true,"stream_options":{"include_usage":true}}""", Alba);
        var output = await GatewayTests.Success(reply);
        foreach (var value in new[] { "consider", "call_1", "lookup", "tool_calls", "reasoning_tokens", "[DONE]" }) Assert.Contains(value, output);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("expired")]
    public async Task Albastar_terminal_errors_never_resubmit_or_download(string state)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"mj_test","state":"STATE","error":{"message":"job stopped"}}""".Replace("STATE", state)));
        using var reply = await host.PostAsync("/api/images", """{"model":"albastar/flux-dev","prompt":"Sky"}""", Alba);
        Assert.False(reply.IsSuccessStatusCode);
        Assert.Contains("job stopped", await reply.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Albastar_chat_detects_errors_after_HTTP_success()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":{"code":"queue_timeout","message":"Queue expired"}}"""));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"albastar/auto","messages":[{"role":"user","content":"Hi"}]}""", Alba);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Contains("Queue expired", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Parakeet_preserves_both_timestamp_fields_and_job_headers()
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json("""{"text":"Hey","duration":2.1,"segments":[{"text":"Hey","start":0,"end":1}],"words":[{"word":"Hey","start":0.1,"end":0.8}]}""");
            response.Headers.Add("X-Job-Id", "mj_abc");
            return response;
        });
        using var reply = await host.PostAsync("/api/transcriptions", """{"model":"albastar/parakeet","audio":"AQID","mediaType":"audio/wav","timestampGranularities":["word","segment"]}""", Alba);
        var result = await Read(reply);
        Assert.Equal(0.8, (double?)result["words"]![0]!["endSecond"]);
        Assert.Equal(1, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Contains("mj_abc", result["providerMetadata"]!.ToString());
        Assert.Equal(2, Assert.Single(host.Requests).RawBody!.Split("timestamp_granularities[]").Length - 1);
    }

    [Fact]
    public async Task Queued_speech_polls_existing_job_and_fetches_public_audio_without_auth()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/speech" => FixtureHost.Json("""{"error":{"code":"queued"},"job_id":"mj_a"}""", HttpStatusCode.ServiceUnavailable),
            "/v1/media/jobs/mj_a?wait=30" => FixtureHost.Json("""{"id":"mj_a","state":"done","results":[{"url":"https://assets.example.com/file.wav","duration_s":2.5}]}"""),
            "/file.wav" => Binary("audio/wav"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/speech", """{"model":"albastar/kokoro/af_heart","text":"Hello"}""", Alba, ("Idempotency-Key", "request-one"));
        var result = await Read(reply);
        Assert.Equal(2.5, (double?)result["usage"]!["duration_s"]);
        Assert.Equal("af_heart", (string?)Assert.Single(host.Requests, r => r.Method == "POST").Body!["voice"]);
        Assert.Equal("request-one", host.Requests.First().Headers["Idempotency-Key"]);
        Assert.All(host.Requests.Skip(1), r => Assert.False(r.Headers.ContainsKey("Idempotency-Key")));
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Music_uses_native_parameters_and_authenticates_the_generation_file()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/music/generations?wait=30" => FixtureHost.Json("""{"id":"j-test","state":"queued","expected_s":90}""", HttpStatusCode.Accepted),
            "/v1/music/generations/j-test?wait=30" => FixtureHost.Json("""{"id":"j-test","state":"done","results":[{"url":"https://api.albastov.com/v1/music/generations/j-test/files/audio.mp3","duration_s":26,"format":"mp3"}]}"""),
            "/v1/music/generations/j-test/files/audio.mp3" => Binary("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/speech", """{"model":"albastar/ace","text":"ambient","providerOptions":{"albastar":{"instrumental":true,"seed":7}}}""", Alba);
        var result = await Read(reply);
        Assert.Equal(26, (int?)result["usage"]!["duration_s"]);
        Assert.Equal("ambient", (string?)host.Requests.First().Body!["prompt"]);
        Assert.True((bool)host.Requests.First().Body!["instrumental"]!);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Alba.Item2, r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Untrusted_music_file_and_cloning_are_rejected()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"j-test","state":"done","results":[{"url":"https://assets.example.com/audio.wav","format":"wav"}]}"""));
        foreach (var model in new[] { "kokoro", "chatterbox", "yue2" })
        {
            using var response = await host.PostAsync("/api/speech", """{"model":"albastar/MODEL","text":"hello","voice":"https://example.com/ref.wav"}""".Replace("MODEL", model), Alba);
            Assert.False(response.IsSuccessStatusCode);
        }
        Assert.Equal("/v1/music/generations?wait=30", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Image_uses_native_job_and_inlines_public_result()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/media/jobs?wait=30" => FixtureHost.Json("""{"id":"mj_test","state":"done","results":[{"url":"https://assets.example.com/img.png","content_type":"image/png","seed":11}]}"""),
            "/img.png" => Binary("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/images", """{"model":"albastar/flux-dev","prompt":"Sky","size":"1024x768","providerOptions":{"albastar":{"steps":16,"priority":"low"}}}""", Alba);
        var result = await Read(reply);
        Assert.Contains(Convert.ToBase64String(Bytes), result["images"]!.ToString());
        Assert.Contains("mj_test", result["providerMetadata"]!.ToString());
        var job = host.Requests.First().Body!;
        Assert.Equal(1024, (int?)job["params"]!["width"]);
        Assert.Equal(16, (int?)job["params"]!["steps"]);
        Assert.Equal("low", (string?)job["priority"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Video_uses_uploaded_first_frame_and_existing_operation_route()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/media/uploads" => FixtureHost.Json("""{"id":"up_test"}""", HttpStatusCode.Created),
            "/v1/media/jobs" => FixtureHost.Json("""{"id":"mj_test","kind":"video","state":"waiting_device"}""", HttpStatusCode.Accepted),
            "/v1/media/jobs/mj_test?wait=30" => FixtureHost.Json("""{"id":"mj_test","model":"ltx-2.3","kind":"video","state":"done","results":[{"url":"https://assets.example.com/clip.mp4","duration_s":5}]}"""),
            "/clip.mp4" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"albastar/ltx-2.3","prompt":"Sky","generateAudio":false,"image":{"type":"file","mediaType":"image/png","data":"AQID"}}""", Alba);
        var operation = (string)(await Read(start))["operation"]!;
        using var done = await host.GetAsync("/api/videos/" + operation, Alba);
        var result = await Read(done);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(Convert.ToBase64String(Bytes), (string?)result["videos"]![0]!["data"]);
        var parameters = host.Requests.ElementAt(1).Body!["params"]!;
        Assert.Equal("up_test", (string?)parameters["first_frame"]);
        Assert.False((bool)parameters["audio"]!);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent(Bytes) { Headers = { ContentType = new(mime) } } };

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, Receipts? writer = null)
        => FixtureHost.StartAsync(reply, services =>
        {
            services.AddDeepScript().AddAlbastar().AddVoicefinder();
            services.AddStreaikReferences();
            if (writer is not null) services.AddSingleton<IUsageWriter>(writer).AddSingleton<IUsageUserIdResolver>(writer).AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["deepscript", "albastar", "albastar-assets", "voicefinder"], configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new Claim("sub", "fixture-user")], "fixture"));
            return next(context);
        }));

    private sealed class Receipts : IUsageWriter, IUsageUserIdResolver
    {
        internal TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Resolve(ClaimsPrincipal? principal) => "fixture-user";
        public Task WriteAsync(UsageRecord record, CancellationToken ct)
        {
            First.TrySetResult(record);
            return Task.CompletedTask;
        }
    }
}
