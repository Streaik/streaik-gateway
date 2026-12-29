using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class ButlerComputeGeluAIGPUtwTests
{
    private static readonly (string, string) Butler = ("X-ButlerCompute-Key", "butler-test");
    private static readonly (string, string) Gelu = ("X-GeluAI-Key", "gelu-test");
    private static readonly (string, string) GPU = ("X-GPUtw-Key", "gtv_test_fixture");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses";
    private const string Speech = "/v1/audio/speech", Transcript = "/v1/audio/transcriptions";
    private const string Isolation = "x-prompt-cache-isolation-key";
    private const string FinalUsage = """{"id":"c","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":4},"completion_tokens_details":{"reasoning_tokens":1}}}""";

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond, Meter? meter = null)
        => StartAsync(request =>
        {
            var key = request.Host switch
            {
                "api.butlercompute.com" => Butler, "api.gelu.ai" => Gelu, "models.gputw.ai" => GPU,
                _ => throw new InvalidOperationException(request.Host)
            };
            Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("x-api-key"));
            Assert.False(request.Headers.ContainsKey(key.Item1));
            return respond(request);
        }, services =>
        {
            services.AddButlerCompute().AddGeluAI().AddGPUtw();
            if (meter is not null) services.AddSingleton<IUsageWriter>(meter).AddSingleton<IUsageUserIdResolver>(meter).AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["butlercompute", "geluai", "gputw"], fixtureProviderSettings: false,
        configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([], "fixture"));
            return next(context);
        }));

    private sealed class Meter : IUsageWriter, IUsageUserIdResolver
    {
        private readonly TaskCompletionSource<UsageRecord> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;
        public string? Resolve(ClaimsPrincipal? principal) => "fixture";
        public Task WriteAsync(UsageRecord record, CancellationToken ct)
        {
            Interlocked.Increment(ref count);
            first.TrySetResult(record);
            return Task.CompletedTask;
        }

        internal async Task<UsageRecord> SingleAsync()
        {
            var record = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, count);
            Assert.Null(record.Cost);
            return record;
        }
    }

    [Fact]
    public async Task Discovery_intersects_authenticated_results_with_verified_capabilities()
    {
        var calls = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/models", r.Path);
            return r.Host switch
            {
                "api.butlercompute.com" when ++calls == 1 => Json("""{"data":[{"id":"cicero","type":"language"},{"id":"cicero"},{"id":"unverified"}]}"""),
                "api.butlercompute.com" => Json("""{"data":[]}"""),
                "api.gelu.ai" => Json("""{"data":[{"id":"org/Case","max_input_tokens":8192,"launch_stage":"preview"}]}"""),
                _ => Json("""{"data":[{"id":"gemma-4-26b-a4b"},{"id":"breezyvoice"},{"id":"breeze-asr-25"},{"id":"minimax-h3"},{"id":"unknown"}]}""")
            };
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Butler, Gelu, GPU);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(row => (string)row["id"]!);
        Assert.Equal("decision", (string?)models["butlercompute/cicero"]["type"]);
        Assert.Equal("language", (string?)models["gputw/gemma-4-26b-a4b"]["type"]);
        Assert.Equal("transcription", (string?)models["gputw/breeze-asr-25"]["type"]);
        Assert.Equal("speech", (string?)models["gputw/breezyvoice"]["type"]);
        Assert.Equal(8192, (int?)models["geluai/org/Case"]["context_window"]);
        Assert.Contains("preview", (string?)models["geluai/org/Case"]["description"]);
        Assert.Equal(5, models.Count);
        Assert.All(models.Values, model => Assert.Null(model["pricing"]));
        using var second = await host.GetAsync("/v1/models", Butler);
        Assert.DoesNotContain("cicero", await GatewayTests.Success(second));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("butlercompute", Chat)]
    [InlineData("butlercompute", Messages)]
    [InlineData("butlercompute", Responses)]
    [InlineData("geluai", Messages)]
    [InlineData("geluai", Responses)]
    [InlineData("gputw", Messages)]
    [InlineData("gputw", Responses)]
    public async Task Native_streams_use_selected_protocol_and_GPUtw_uses_shared_chat_bridge(string provider, string route)
    {
        var model = provider == "gputw" ? "gemma-4-26b-a4b" : "org/Unlisted";
        await using var host = await Start(Reply);
        var input = route == Responses ? "\"input\":\"Hello\"" : "\"messages\":[{\"role\":\"user\",\"content\":\"Hello\"}],\"max_tokens\":50";
        using var response = await host.PostAsync(route, $$"""{"model":"{{provider}}/{{model}}","stream":true,{{input}}}""",
            provider switch { "geluai" => Gelu, "gputw" => GPU, _ => Butler }, (Isolation, "workspace"), ("Cache-Control", "no-store"));
        var stream = await GatewayTests.Success(response);
        Assert.Contains(route switch { Messages => "message_stop", Responses => "response.completed", _ => "[DONE]" }, stream);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "gputw" ? Chat : route, sent.Path);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(provider == "geluai", sent.Headers.ContainsKey(Isolation));
        if (provider == "geluai") Assert.Equal("no-store", sent.Headers["Cache-Control"]);
        if (sent.Path == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("geluai/org/Case", Chat)]
    [InlineData("geluai/org/Case", "/api/chat")]
    [InlineData("butlercompute/org/Case", "/api/chat")]
    [InlineData("gputw/gemma-4-26b-a4b", Chat)]
    [InlineData("gputw/gemma-4-26b-a4b", "/api/chat")]
    public async Task Chat_meters_final_empty_choices_once_without_a_price(string model, string route)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Chat, r.Path);
            Assert.True(r.Stream);
            if (r.Host == "api.gelu.ai") Assert.True((bool?)r.Body!["stream_options"]!["include_usage"]);
            return Sse("""{"id":"c","choices":[{"index":0,"delta":{"reasoning_content":"thinking"}}]}""",
                """{"id":"c","choices":[{"index":0,"delta":{"content":"answer"},"finish_reason":"stop"}]}""", FinalUsage, "[DONE]");
        }, meter);
        using var response = await host.PostAsync(route, route == Chat
            ? $$"""{"model":"{{model}}","stream":true,"messages":[{"role":"user","content":"Hi"}]}"""
            : $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""",
            model.Split('/')[0] switch { "geluai" => Gelu, "gputw" => GPU, _ => Butler });
        var wire = await GatewayTests.Success(response);
        Assert.Contains("answer", wire);
        Assert.Contains("thinking", wire);
        if (route == Chat)
        {
            Assert.Contains("\"cached_tokens\":4", wire);
            Assert.Contains("\"reasoning_tokens\":1", wire);
        }
        Assert.Contains("[DONE]", wire);
        Assert.DoesNotContain("\"cost\":0", wire);
        var record = await meter.SingleAsync();
        Assert.Equal(8, record.InputTokens);
        Assert.Equal(3, record.OutputTokens);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Gelu_incomplete_stream_preserves_reasoning_and_reported_usage()
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Responses, r.Path);
            Assert.Equal("opaque", (string?)r.Body!["input"]![0]!["encrypted_content"]);
            return Sse("""{"type":"response.incomplete","sequence_number":2,"response":{"id":"resp_1","model":"org/Case","status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[],"usage":{"input_tokens":8,"input_tokens_details":{"cached_tokens":4},"output_tokens":3,"output_tokens_details":{"reasoning_tokens":1},"total_tokens":11}}}""");
        }, meter);
        using var response = await host.PostAsync(Responses, """
            {"model":"geluai/org/Case","stream":true,"input":[{"type":"reasoning","id":"rs_x","summary":[],"encrypted_content":"opaque"},
            {"role":"user","content":"Next"}],"include":["reasoning.encrypted_content"]}
            """, Gelu);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.incomplete", wire);
        Assert.Contains("max_output_tokens", wire);
        Assert.Contains("\"cached_tokens\":4", wire);
        Assert.Equal(3, (await meter.SingleAsync()).OutputTokens);
    }

    [Fact]
    public async Task Gelu_preserves_replay_and_caps_and_does_not_weaken_refused_requests()
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => Reply(r),
            Responses => Json("""{"error":{"message":"No stored conversation","code":400}}""", HttpStatusCode.BadRequest),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"geluai/org/Case","messages":[{"role":"user","content":"Hi"},
             {"role":"assistant","content":null,"reasoning_content":"keep","tool_calls":[{"id":"t","type":"function","function":{"name":"find","arguments":"{}"}}]},
             {"role":"tool","tool_call_id":"t","content":"found"}],"max_tokens":17,"prompt_cache_key":"scope","geluai":{"top_k":5}}
            """, Gelu);
        await GatewayTests.Success(response);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal(17, (int?)body["max_completion_tokens"]);
        Assert.Null(body["max_tokens"]);
        Assert.Equal(5, (int?)body["top_k"]);
        Assert.Equal("scope", (string?)body["prompt_cache_key"]);
        Assert.Equal("keep", (string?)body["messages"]![1]!["reasoning_content"]);
        Assert.Equal("t", (string?)body["messages"]![2]!["tool_call_id"]);
        using var refused = await host.PostAsync(Responses, """{"model":"geluai/org/Case","input":"next","previous_response_id":"prev"}""", Gelu);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Single(host.Requests); // The Gateway rejects stored continuations before dispatch.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Butler_decisions_use_the_matching_native_shape(bool sdk)
    {
        var meter = new Meter();
        await using var host = await Start(r => r.Path switch
        {
            "/v1/decisions" when (string?)r.Body!["questions"]![0]!["type"] == "predicate" => Json("""
                {"model":"cicero","answers":[{"name":"flag","type":"predicate","probability":0.75}],"usage":{"input_tokens":9,"output_tokens":1,"total_tokens":10}}
                """),
            "/v1/systemone" when (string?)r.Body!["questions"]!["flag"]!["type"] == "noul" => Json("""
                {"model":"cicero","answers":{"flag":{"type":"noul","noul":0.75}},"usage":{"input_tokens":9,"output_tokens":1},"extra":{"trace":3}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        }, meter);
        using var response = await host.PostAsync(sdk ? "/api/decisions" : "/v1/decisions", sdk
            ? """{"model":"butlercompute/cicero","state":[{"type":"text","text":"test"}],"questions":{"flag":{"type":"boolean","instructions":"Is it present?"}}}"""
            : """{"model":"butlercompute/cicero","input":"test","questions":[{"type":"predicate","name":"flag","instructions":"Is it present?"}]}""", Butler);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.75", wire);
        if (sdk) Assert.Contains("trace", wire);
        Assert.Equal("cicero", (string?)Assert.Single(host.Requests).Body!["model"]);
        Assert.Equal(9, (await meter.SingleAsync()).InputTokens);
    }

    [Fact]
    public async Task GPUtw_only_accepts_inline_images_and_keeps_Gemma_controls()
    {
        await using var host = await Start(Reply);
        static string Payload(string url, int count) => JsonSerializer.Serialize(new
        {
            model = "gputw/gemma-4-26b-a4b", messages = new[] { new { role = "user", content = Enumerable.Repeat(new { type = "image_url", image_url = new { url } }, count) } },
            chat_template_kwargs = new { enable_thinking = false }, response_format = new { type = "json_object" }
        });
        const string image = "data:image/png;base64,AQID";
        foreach (var invalid in new[] { Payload("https://example.com/image.jpg", 1), Payload(image, 5), Payload("data:image/gif;base64,AQID", 1) })
        {
            using var rejected = await host.PostAsync(Chat, invalid, GPU);
            Assert.False(rejected.IsSuccessStatusCode);
        }
        using var video = await host.PostAsync("/api/videos", """{"model":"gputw/minimax-h3","prompt":"waves"}""", GPU);
        Assert.False(video.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync(Chat, Payload(image, 4), GPU);
        await GatewayTests.Success(response);
        var body = Assert.Single(host.Requests).Body!;
        Assert.False((bool?)body["chat_template_kwargs"]!["enable_thinking"]);
        Assert.Equal("json_object", (string?)body["response_format"]!["type"]);
    }

    [Theory]
    [InlineData(Speech)]
    [InlineData("/api/chat")]
    public async Task GPUtw_speech_preserves_audio_and_counts_trimmed_characters(string route)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Speech, r.Path);
            Assert.Equal("breezyvoice", (string?)r.Body!["model"]);
            Assert.Equal("tw-female-1", (string?)r.Body!["voice"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
        }, meter);
        using var reply = await host.PostAsync(route, route == Speech
            ? """{"model":"gputw/breezyvoice","input":" 你好 ","voice":"tw-female-1","response_format":"mp3"}"""
            : """{"model":"gputw/breezyvoice","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":" 你好 "}]}]}""", GPU);
        if (route == Speech) Assert.Equal(new byte[] { 1, 2, 3 }, await reply.Content.ReadAsByteArrayAsync());
        else
        {
            var wire = await GatewayTests.Success(reply);
            Assert.Contains("AQID", wire);
            Assert.Contains("providerExecuted", wire);
        }
        Assert.Equal(2, (await meter.SingleAsync()).Usage.GetProperty("input_characters").GetInt32());
    }

    [Fact]
    public async Task GPUtw_rejects_nonpreset_voices_and_test_key_overflow_before_sending()
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        foreach (var body in new[] { new { model = "gputw/breezyvoice", voice = "custom", input = "hello" },
            new { model = "gputw/breezyvoice", voice = "tw-female-1", input = new string('x', 201) } })
        {
            using var response = await host.PostAsync(Speech, JsonSerializer.Serialize(body), GPU);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("verbose_json")]
    [InlineData("srt")]
    [InlineData("vtt")]
    public async Task GPUtw_transcription_keeps_multipart_and_raw_response(string format)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Transcript, r.Path);
            Assert.Contains("breeze-asr-25", r.RawBody);
            Assert.Contains(format, r.RawBody);
            Assert.Contains("meeting.wav", r.RawBody);
            return format == "verbose_json" ? Json("""{"text":"hello","duration":12.48,"segments":[{"start":0,"end":12.48,"text":"hello"}]}""")
                : new(HttpStatusCode.OK) { Content = new StringContent("subtitle", System.Text.Encoding.UTF8, format == "vtt" ? "text/vtt" : "application/x-subrip") };
        }, meter);
        using var form = new MultipartFormDataContent
        {
            { new StringContent("gputw/breeze-asr-25"), "model" }, { new StringContent(format), "response_format" },
            { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "meeting.wav" }
        };
        using var reply = await host.PostFormAsync(Transcript, form, GPU);
        var result = await GatewayTests.Success(reply);
        if (format != "verbose_json") Assert.Equal("subtitle", result);
        else
        {
            Assert.Contains("segments", result);
            Assert.Equal(12.48, (await meter.SingleAsync()).Usage.GetProperty("audio_seconds").GetDouble());
        }
    }

    [Fact]
    public async Task Gelu_forwards_forced_choice_for_native_refusal_without_downgrading_it()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("required", (string?)r.Body!["tool_choice"]);
            return Json("""{"error":{"code":400,"message":"tool_choice required is not supported"}}""", HttpStatusCode.BadRequest);
        });
        using var reply = await host.PostAsync(Chat, """
            {"model":"geluai/org/Case","messages":[{"role":"user","content":"go"}],"tools":[{"type":"function","function":{"name":"find","parameters":{"type":"object"}}}],"tool_choice":"required"}
            """, Gelu);
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData("/api/chat")]
    public async Task GPUtw_chat_transcription_records_duration_without_a_cost(string route)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Transcript, r.Path);
            Assert.Contains("verbose_json", r.RawBody);
            return Json("""{"text":"hello","duration":1.25,"language":"zh","segments":[{"text":"hello","start":0,"end":1.25}]}""");
        }, meter);
        using var reply = await host.PostAsync(route, route == Chat
            ? """{"model":"gputw/breeze-asr-25","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}"""
            : """{"model":"gputw/breeze-asr-25","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}""", GPU);
        var result = await GatewayTests.Success(reply);
        Assert.Contains("hello", result);
        if (route == "/api/chat") Assert.Contains("providerExecuted", result);
        Assert.Equal(1.25, (await meter.SingleAsync()).Usage.GetProperty("audio_seconds").GetDouble());
    }

    [Fact]
    public async Task Configured_credentials_and_Gelu_rendered_prompt_completions_are_backend_only()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BUTLERCOMPUTE_API_KEY"] = Butler.Item2, ["GELU_API_KEY"] = Gelu.Item2, ["GPUTW_API_KEY"] = "infrastructure"
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(settings).AddButlerCompute().AddGeluAI().AddGPUtw();
        services.AddHttpClient("geluai").ConfigurePrimaryHttpMessageHandler(() => new PromptHandler());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var keys = scope.ServiceProvider.GetRequiredService<IProviderCredentials>();
        Assert.Equal(Butler.Item2, keys.GetApiKey("butlercompute"));
        Assert.Null(keys.GetApiKey("gputw"));
        settings["GPUTW_MODEL_KEY"] = GPU.Item2;
        Assert.Equal(GPU.Item2, keys.GetApiKey("gputw"));
        var native = scope.ServiceProvider.GetRequiredService<GeluAICompletions>();
        var prompt = JsonSerializer.SerializeToElement(new { model = "org/Base", prompt = "Hi", max_tokens = 8 });
        Assert.Equal("ok", (await native.CompleteAsync(prompt)).GetProperty("choices")[0].GetProperty("text").GetString());
        var frames = await native.StreamAsync(prompt).ToListAsync();
        Assert.Equal(11, frames.Last().GetProperty("usage").GetProperty("total_tokens").GetInt32());
    }

    private sealed class PromptHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://api.gelu.ai/v1/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer " + Gelu.Item2, request.Headers.Authorization?.ToString());
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("Hi", (string?)body["prompt"]);
            Assert.Equal(8, (int?)body["max_tokens"]);
            Assert.Null(body["messages"]);
            const string text = """{"choices":[{"index":0,"text":"ok","finish_reason":"stop"}]}""";
            if ((bool?)body["stream"] != true) return Json(text);
            Assert.True((bool?)body["stream_options"]!["include_usage"]);
            return Sse(text, FinalUsage, "[DONE]");
        }
    }
}
