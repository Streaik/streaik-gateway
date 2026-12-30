using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class EevoVoicesAzGenZiTests
{
    private static readonly (string, string) Eevo = ("X-Eevo-Key", "eevo_fixture");
    private static readonly (string, string) Voice = ("X-VoicesAz-Key", "vz_fixture");
    private static readonly (string, string) GenZi = ("X-GenZiAI-Key", "gzi_fixture");
    private const string Models = """
        {"object":"list","data":[
          {"id":"openai/gpt-4.1","display_name":"GPT","status":"active","context_length":1048000,"max_completion_tokens":4096,
           "api_protocols":["ChatCompletions","Responses","Anthropic"],"active_pricing":{"input":2,"output":8,"cache_read":0.5,"currency":"USD"}},
          {"id":"claude-sonnet-5","status":"active","metadata":{"api_protocols":["Anthropic"]}},
          {"id":"gpt-5.4-pro","status":"active","api_protocols":["Responses"]},
          {"id":"BAAI/bge-m3","status":"active","metadata":{"media_kind":"embedding","media_unit":"input_text_tokens","media_rate_usd":1e-8}},
          {"id":"gpt-4o-mini-transcribe","status":"active","metadata":{"media_kind":"transcription"},"active_pricing":{"input":1.25,"output":5,"currency":"USD"}},
          {"id":"scribe-v2","status":"active","metadata":{"media_kind":"audio"}},
          {"id":"suno-v6","status":"active","modality":"api","metadata":{"media_kind":"audio"}},
          {"id":"exa-web-search","status":"active","modality":"api","metadata":{"media_kind":"image"}},
          {"id":"tripo-p2","status":"active","modality":"image","metadata":{"media_kind":"model3d"}},
          {"id":"kling-v4","status":"active","metadata":{"media_kind":"video"}},
          {"id":"old","status":"retired","api_protocols":["Responses"]}]}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, TimeProvider? clock = null)
        => FixtureHost.StartAsync(handler, configure: services =>
        {
            services.AddEevo().AddVoicesAz().AddGenZiAI();
            services.AddSingleton<TimeProvider>(clock ?? new PollClock());
        }, additionalHttpClients: ["eevo", "voicesaz", "voicesaz-assets", "genziai"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Data(string data) => FixtureHost.Json("{\"success\":true,\"data\":" + data + "}");

    [Fact]
    public async Task Models_use_static_public_and_account_specific_sources()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(Models),
            "/api/get-voices/1" => Data("""{"voices":[{"id":41,"full_name":"Aysel","languages":[{"code":"az"}]},{"id":42,"available":false}],"meta":{"current_page":1,"last_page":2}}"""),
            "/api/get-voices/2" => Data("""{"voices":[{"id":41},{"id":99,"is_public":false,"full_name":"Private"}],"meta":{"current_page":2,"last_page":2}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Eevo, GenZi, Voice);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(rows, r => (string?)r!["id"] == id)!;
        Assert.Equal(6, rows.Count(r => r!["id"]!.ToString().StartsWith("eevo/", StringComparison.Ordinal)));
        Assert.Equal("decision", (string?)Model("eevo/eevo-1")["type"]);
        Assert.Equal("speech", (string?)Model("voicesaz/text-to-speech/41")["type"]);
        Assert.Equal("voice", (string?)Model("voicesaz/text-to-speech/99")["tags"]![0]);
        Assert.DoesNotContain(rows, r => r!["id"]!.ToString() == "voicesaz/text-to-speech/42");
        Assert.Equal("transcription", (string?)Model("voicesaz/speech-to-text")["type"]);
        Assert.Equal(4, rows.Count(r => r!["id"]!.ToString().StartsWith("genziai/", StringComparison.Ordinal)));
        Assert.Equal("embedding", (string?)Model("genziai/BAAI/bge-m3")["type"]);
        Assert.Equal(4096, (int?)Model("genziai/openai/gpt-4.1")["max_tokens"]);
        Assert.Equal(1048000, (int?)Model("genziai/openai/gpt-4.1")["context_window"]);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "ai.genzicorp.com").Headers.ContainsKey("Authorization"));
        Assert.All(host.Requests.Where(r => r.Host == "voices.az"), r => Assert.Equal(Voice.Item2, r.Headers["X-API-KEY"]));
    }

    [Theory]
    [InlineData("/api/decisions")]
    [InlineData("/v1/decisions")]
    public async Task Eevo_maps_questions_assets_and_bills_input_once(string path)
    {
        var sdk = path == "/api/decisions";
        await using var host = await Start(r => FixtureHost.Json($$$"""
            {"id":"dec_example","model":"eevo-1.4","answers":{"risk":{"type":"noul","noul":0.04,"confidence":0.96},
              "level":{"type":"score","score":0.8,"probabilities":{"0":0.2,"1":0.8},"legend":{"0":"Low","1":"High"},"confidence":0.8},
              "route":{"type":"choice","choice":"{{{(sdk ? "a" : "option-0")}}}","probabilities":{"{{{(sdk ? "a" : "option-0")}}}":0.7,"{{{(sdk ? "b" : "option-1")}}}":0.3}} },
              "usage":{"input_tokens":412,"output_tokens":2},"meta":{"orderings":3}}
            """));
        using var response = await host.PostAsync(path, sdk ? """
            {"model":"eevo/eevo-1","state":[{"type":"json","value":{"order":100}},{"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}],
             "questions":{"risk":{"type":"boolean","instructions":"Risk?"},"level":{"type":"score","criteria":["Low","High"]},"route":{"type":"choice","criteria":{"a":null,"b":"other"}}},
             "providerOptions":{"eevo":{"share_with_org":false}}}
            """ : """
            {"model":"eevo/eevo-1","input":[{"role":"user","content":[{"type":"input_text","text":"test"},{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "share_with_org":false,"questions":[{"name":"risk","type":"predicate","instructions":"Risk?"},{"name":"level","type":"score","instructions":"Rate","levels":[{"label":"Low"},{"label":"High"}]},
             {"name":"route","type":"choice","instructions":"Choose","choices":[{"value":"a"},{"value":"b"}]}]}
            """, Eevo);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests, r => r.Host == "eevo.io");
        Assert.Equal("/api/v1/systemone", sent.Path);
        Assert.Equal("Bearer " + Eevo.Item2, sent.Headers["Authorization"]);
        Assert.Equal("noul", (string?)sent.Body!["questions"]!["risk"]!["type"]);
        Assert.Equal("AQID", (string?)sent.Body["assets"]!["image1"]!["data_base64"]);
        Assert.False((bool?)sent.Body["share_with_org"]);
        Assert.Equal(0.000017304m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(3, (int?)result["providerMetadata"]!["eevo"]!["meta"]!["orderings"]);
        Assert.Equal(2, (int?)result["usage"]![sdk ? "outputTokens" : "output_tokens"]);
        Assert.Equal(0.04, (double?)(sdk ? result["answers"]!["risk"] : result["answers"]![0])!["probability"]);
    }

    [Fact]
    public async Task Box_preserves_normalized_edges_and_native_probability()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"eevo-1.4","answers":{"x":{"type":"box","found":0.9,"box":{"left":0.1,"top":0.2,"right":0.8,"bottom":0.7}}},"usage":{"input_tokens":1,"output_tokens":0}}
            """));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"eevo/eevo-1.4","state":[{"type":"text","text":"Photo"}],"questions":{"x":{"type":"box","instructions":"Find package"}},
             "providerOptions":{"eevo":{"assets":{"photo":{"format":"jpeg","data_base64":"AQID"}}}}}
            """, Eevo);
        var result = await Read(response);
        Assert.Equal(0.8, (double?)result["answers"]!["x"]!["box"]!["right"]);
        Assert.Equal(0.9, (double?)result["providerMetadata"]!["eevo"]!["answers"]!["x"]!["found"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    public async Task Eevo_distinguishes_missing_and_zero_input_usage(string count)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"model":"eevo-1.4","answers":{"x":{"type":"noul","noul":0.9,"confidence":0.9}},"usage":{"input_tokens":{{{count}}},"output_tokens":0}}
            """));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"eevo/eevo-1","state":[{"type":"text","text":"test"}],"questions":{"x":{"type":"boolean","instructions":"True?"}}}
            """, Eevo);
        var result = await Read(response);
        Assert.Equal(count == "0" ? 0m : (decimal?)null, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task GenZi_native_protocols_keep_options_and_nested_slugs(string path, bool streaming)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(path, "genziai/openai/gpt-4.1", streaming);
        body["future_option"] = new JsonArray(true, 3);
        using var response = await host.PostAsync(path, body.ToJsonString(), GenZi);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Path == path);
        Assert.Equal("ai.genzicorp.com", sent.Host);
        Assert.Equal("Bearer " + GenZi.Item2, sent.Headers["Authorization"]);
        Assert.Equal("openai/gpt-4.1", (string?)sent.Body!["model"]);
        Assert.Equal("[true,3]", sent.Body["future_option"]!.ToJsonString());
        if (path == "/v1/messages") Assert.True(sent.Headers.ContainsKey("anthropic-version"));
    }

    [Theory]
    [InlineData("openai/gpt-4.1", "/v1/chat/completions")]
    [InlineData("claude-sonnet-5", "/v1/messages")]
    [InlineData("gpt-5.2-codex", "/v1/responses")]
    public async Task GenZi_compatibility_chat_selects_one_protocol(string model, string expected)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(Models),
            "/v1/chat/completions" => FixtureHost.Sse(
                """{"id":"c","object":"chat.completion.chunk","created":1,"model":"openai/gpt-4.1","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
                """{"id":"c","object":"chat.completion.chunk","created":1,"model":"openai/gpt-4.1","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20},"billing":{"fixture":"native-only"}}""", "[DONE]"),
            _ => FixtureHost.Reply(r)
        });
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"genziai/{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}
            """, GenZi);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Equal(expected, Assert.Single(host.Requests, r => r.Method == "POST").Path);
        if (expected == "/v1/chat/completions")
        {
            Assert.Contains("native-only", output);
            Assert.Contains("\"prompt_tokens\":12", output);
            Assert.DoesNotContain("\"cost\":", output);
        }
    }

    [Fact]
    public async Task GenZi_embeddings_keep_native_billing_without_inferring_cost()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"BAAI/bge-m3","data":[{"object":"embedding","index":0,"embedding":[0.125]}],
             "usage":{"prompt_tokens":3,"total_tokens":3},"billing":{"fixture":"native-only"}}
            """));
        using var response = await host.PostAsync("/v1/embeddings", """{"model":"genziai/BAAI/bge-m3","input":"test"}""", GenZi);
        var result = await Read(response);
        Assert.Equal("BAAI/bge-m3", (string?)Assert.Single(host.Requests, r => r.Path == "/v1/embeddings").Body!["model"]);
        Assert.Equal("native-only", (string?)result["billing"]!["fixture"]);
        Assert.Equal(3, (int?)result["usage"]!["total_tokens"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task GenZi_Messages_final_usage_supersedes_start_and_retains_extensions()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json(Models) : FixtureHost.Sse(
            """{"type":"message_start","message":{"type":"message","id":"msg_1","model":"claude-sonnet-5","role":"assistant","content":[],"usage":{"input_tokens":0,"output_tokens":0}}}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":37,"output_tokens":4},"billing":{"fixture":"native-only"}}""",
            """{"type":"message_stop"}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"genziai/claude-sonnet-5","providerMetadata":{"genziai":{"future_option":true}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}
            """, GenZi);
        var output = await GatewayTests.Success(response);
        Assert.True((bool?)Assert.Single(host.Requests, r => r.Path == "/v1/messages").Body!["future_option"]);
        Assert.Contains("native-only", output);
        Assert.Contains("\"input_tokens\":37", output);
        Assert.DoesNotContain("\"cost\":", output);
    }

    [Fact]
    public void GenZi_does_not_inherit_unverified_capabilities()
    {
        var registrations = new ServiceCollection().AddGenZiAI();
        foreach (var type in new[] { typeof(IVideoProvider), typeof(ISpeechProvider), typeof(IImageProvider), typeof(IRerankingProvider), typeof(ITranscriptionProvider) })
            Assert.DoesNotContain(registrations, d => d.ServiceType == type && Equals(d.ServiceKey, "genziai"));
    }

    [Theory]
    [InlineData("/api/speech")]
    [InlineData("/api/chat")]
    public async Task Speech_downloads_only_the_clean_export_without_credentials(string path)
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/api/languages?service=text-to-speech" => Data("""{"languages":[{"code":"az","id":6}]}"""),
            "/api/services/text-to-speech/synthesize" => Data("""{"request_id":"run1","project":5821}"""),
            "/api/services/text-to-speech/get-response/run1" when ++polls == 1 => Data("""{"status":"IN_PROGRESS","percentage":95}"""),
            "/api/services/text-to-speech/get-response/run1" => Data("""{"status":"COMPLETED","duration":7.44,"file":"https://storage.voices.az/full.mp3?v=42","preview_url":"https://storage.voices.az/preview.mp3","free":false,"outdated":false}"""),
            "/full.mp3?v=42" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            "/api/services/text-to-speech/5821" => Data("""{"project":{"id":5821,"is_paid":true,"price":{"amount":"0.04","currency":"AZN"}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(path, path == "/api/chat" ? """
            {"model":"voicesaz/text-to-speech/41","providerMetadata":{"voicesaz":{"language":"az","emotion":"happy"}},"messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"Salam"}]}]}
            """ : """
            {"model":"voicesaz/text-to-speech/41","text":"Salam","language":"az","providerOptions":{"voicesaz":{"emotion":"happy"}}}
            """, Voice, ("Idempotency-Key", "voice-1"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("AQID", output);
        Assert.Contains("AZN", output);
        Assert.DoesNotContain("\"cost\":", output);
        if (path == "/api/chat") Assert.Contains("synthesize_speech", output);
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("voice-1", submit.Headers["Idempotency-Key"]);
        Assert.Equal(41, (int?)submit.Body!["voice_id"]);
        Assert.Equal(6, (int?)submit.Body["language_id"]);
        Assert.Equal("happy", (string?)submit.Body["emotion"]);
        Assert.True((bool?)submit.Body["export"]);
        var download = Assert.Single(host.Requests, r => r.Host == "storage.voices.az");
        Assert.False(download.Headers.ContainsKey("X-API-KEY"));
        Assert.False(download.Headers.ContainsKey("Authorization"));
        Assert.All(host.Requests.Where(r => r.Host == "voices.az"), r => Assert.Equal(Voice.Item2, r.Headers["X-API-KEY"]));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public async Task Recognition_waits_for_final_blocks_and_keeps_native_price(int status, bool silent)
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/api/languages?service=speech-to-text" => Data("""{"languages":[{"code":"en","id":1}]}"""),
            "/api/services/speech-to-text/recognize" => Data("""{"request_id":"run2","project_id":6103,"duration":184,"price":{"amount":"0.92","currency":"AZN"}}"""),
            "/api/services/speech-to-text/6103" when ++polls == 1 => Data("""{"project":{"id":6103,"status":{"id":3},"body":{"percentage":95,"blocks":[{"text":"partial"}]}}}"""),
            "/api/services/speech-to-text/6103" => Data($$$$"""
                {"project":{"id":6103,"duration":184,"language":{"code":"en"},"status":{"id":{{{{status}}}}},"body":{"percentage":100,
                 "no_speech":{{{{(silent ? "true" : "false")}}}},"blocks":[{"text":"complete","start":0.32,"end":3.11,"needs_check":true}]}}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"voicesaz/speech-to-text","audio":"AQID","mediaType":"audio/wav","providerOptions":{"voicesaz":{"language":"en-US","diarize":2,"remove_background":true}}}
            """, Voice);
        var result = await Read(response);
        Assert.Equal(silent ? "" : "complete", (string?)result["text"]);
        Assert.Equal(184, (double?)result["durationInSeconds"]);
        if (!silent) Assert.Equal(0.32, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Equal("AZN", (string?)result["providerMetadata"]!["voicesaz"]!["queued"]!["price"]!["currency"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Contains("name=voice", submit.RawBody!.Replace("\"", ""));
        Assert.Contains("diarize", submit.RawBody);
        Assert.Equal(2, polls);
    }

    [Theory]
    [InlineData("FAILED")]
    [InlineData("COMPLETED")]
    [InlineData("IN_PROGRESS")]
    public async Task Unusable_or_stuck_synthesis_never_requeues_or_downloads_preview(string status)
    {
        var clock = new PollClock();
        await using var host = await Start(r => r.Method == "POST" ? Data("""{"request_id":"test","project":1}""")
            : Data($$"""{"status":"{{status}}","file":null,"export_error":"insufficient_balance","preview_url":"https://storage.voices.az/preview.mp3"}"""), clock);
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"voicesaz/text-to-speech","input":"test"}""", Voice);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.DoesNotContain(host.Requests, r => r.Host == "storage.voices.az");
        Assert.Equal(status == "IN_PROGRESS" ? 150 : 1, clock.Delays.Count);
        if (status == "IN_PROGRESS")
        {
            Assert.All(clock.Delays.Take(15), t => Assert.Equal(TimeSpan.FromSeconds(1), t));
            Assert.All(clock.Delays.Skip(15), t => Assert.Equal(TimeSpan.FromSeconds(2), t));
        }
    }

    [Fact]
    public async Task Rate_limit_delays_poll_without_a_second_debit()
    {
        var clock = new PollClock();
        var polls = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "POST") return Data("""{"request_id":"run3","project":3}""");
            if (r.Host == "storage.voices.az") return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            if (++polls > 1) return Data("""{"status":"COMPLETED","duration":1.8,"file":"https://storage.voices.az/full.mp3","free":true}""");
            var limited = FixtureHost.Json("""{"success":false,"error":{"message":"Wait","type":"rate_limited"}}""", HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return limited;
        }, clock);
        using var response = await host.PostAsync("/api/speech", """{"model":"voicesaz/text-to-speech","text":"test"}""", Voice);
        var result = await Read(response);
        Assert.Equal(1.8, (double?)result["usage"]!["duration"]);
        Assert.True((bool?)result["providerMetadata"]!["voicesaz"]!["free"]);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(7) }, clock.Delays);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData("{\"status\":\"error\",\"message\":\"Invalid voice\",\"errors\":{\"voice\":[\"Invalid voice\"]}}", "Invalid voice")]
    [InlineData("{\"success\":false,\"error\":{\"message\":\"Not offered\",\"type\":\"premium_voice_unavailable\"}}", "Not offered")]
    public async Task Voices_errors_stop_before_polling(string json, string diagnostic)
    {
        await using var host = await Start(_ => FixtureHost.Json(json, HttpStatusCode.UnprocessableEntity));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"voicesaz/text-to-speech","input":"test"}""", Voice);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(diagnostic, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Recognition_never_returns_unpaid_or_rejected_text()
    {
        await using var host = await Start(r => r.Method == "POST" ? Data("""{"project_id":4,"request_id":"run4"}""")
            : Data("""{"project":{"id":4,"status":{"id":5},"body":{"percentage":100,"unpaid":true,"blocks":[{"text":"partial"}]}}}"""));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("voicesaz/speech-to-text"), "model");
        form.Add(new StringContent("6"), "language_id");
        var sound = new ByteArrayContent([1, 2, 3]);
        sound.Headers.ContentType = new("audio/wav");
        form.Add(sound, "file", "test.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Voice);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain("partial", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Cancellation_while_waiting_does_not_poll_or_resubmit()
    {
        var clock = new PausedClock();
        await using var host = await Start(_ => Data("""{"request_id":"run5","project":5}"""), clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/speech")
            { Content = JsonContent.Create(new { model = "voicesaz/text-to-speech", input = "test" }) };
        request.Headers.Add(Voice.Item1, Voice.Item2);
        using var cancellation = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancellation.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(host.Requests);
    }

    private sealed class PausedClock : TimeProvider
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waiting.TrySetResult();
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }

    private sealed class PollClock : TimeProvider
    {
        private long ticks;
        public readonly List<TimeSpan> Delays = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            ticks += dueTime.Ticks;
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
        }
    }
}
