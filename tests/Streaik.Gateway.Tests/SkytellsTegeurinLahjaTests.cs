using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class SkytellsTegeurinLahjaTests
{
    private static readonly (string, string) Sky = ("X-Skytells-Key", "sky-test");
    private static readonly (string, string) Tegeurin = ("X-TegeurinAI-Key", "tegeurin-test");
    private static readonly (string, string) Lahja = ("X-Lahja-Key", "lahja-test");
    private const string Chat = "/v1/chat/completions", Ui = "/api/chat";
    private const string Models = """
        [{"namespace":"gpt-5.4-mini","name":"GPT-5.4 Mini\r\n","type":"text","metadata":{"openai_compatible":true},
          "vendor":{"slug":"openai"},"pricing":{"unit":"million_token","currency":"USD","amount":4.5,"criterias":[
            {"field":"token_type","operator":"==","value":"input","unit":"million_token","billable_price":0.75},
            {"field":"token_type","operator":"==","value":"cached_input","unit":"million_token","billable_price":0.075},
            {"field":"token_type","operator":"==","value":"output","unit":"million_token","billable_price":4.5}]}},
         {"namespace":"gpt-5","type":"text","metadata":{"openai_compatible":true},
          "pricing":{"unit":"million_token","currency":"USD","criterias":[
            {"field":"token_type","operator":"==","value":"input","unit":"token","billable_price":0.0005},
            {"field":"token_type","operator":"==","value":"output","unit":"token","billable_price":0.00125}]}},
         {"namespace":"truefusion","type":"image","metadata":{"openai_compatible":false}},
         {"namespace":"prediction","type":"text","metadata":{"openai_compatible":false}},
         {"namespace":"job","type":"text","metadata":{"openai_compatible":true,"async":true}},
         {"namespace":"offline","type":"text","metadata":{"openai_compatible":true},"status":"offline"}]
        """;

    [Fact]
    public async Task Discovery_uses_only_key_scoped_inference_models_and_supported_static_audio_aliases()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.lahja.dev", "/v1/models", "GET"), (request.Host, request.Path, request.Method));
            return FixtureHost.Json("""{"data":[{"id":"google/gemma-4-31b-it"},{"id":"google/gemma-4-31b-it:arabic-gulf"}]}""");
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Sky, Tegeurin, Lahja);
        var rows = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(rows, row => (string?)row?["id"] == id)!;
        Assert.Equal(2, rows.Count(row => ((string)row!["id"]!).StartsWith("skytells/", StringComparison.Ordinal)));
        Assert.Null(Model("skytells/gpt-5")["pricing"]);
        var mini = Model("skytells/gpt-5.4-mini");
        Assert.Equal("GPT-5.4 Mini", (string?)mini["name"]);
        Assert.Equal("language", (string?)mini["type"]);
        var pricing = mini["pricing"]!;
        Assert.Equal(0.00000075m, (decimal?)pricing["input"]);
        Assert.Equal(0.000000075m, (decimal?)pricing["input_cache_read"]);
        Assert.Equal(0.0000045m, (decimal?)pricing["output"]);
        Assert.Null(pricing["currency"]);
        Assert.Equal(4096, (int?)Model("tegeurinai/tegeurin-chat")["max_tokens"]);
        Assert.Equal("speech", (string?)Model("tegeurinai/tegeurin-voice")["type"]);
        Assert.Equal("transcription", (string?)Model("tegeurinai/tegeurin-listen")["type"]);
        Assert.Equal("transcription", (string?)Model("tegeurinai/tegeurin-diarization")["type"]);
        Assert.Equal(8192, (int?)Model("lahja/google/gemma-4-31b-it:arabic-gulf")["context_window"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData(Ui, true)]
    public async Task Skytells_routes_native_inference_and_keeps_safety_and_usage(string route, bool stream)
    {
        const string result = """
            {"id":"resp_1","object":"response","created_at":1,"model":"gpt-5.4-mini","status":"completed","output":[],"content_filters":[],"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11,"input_tokens_details":{"cached_tokens":2}}}
            """;
        var probe = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal(route == Chat ? Chat : "/v1/responses", request.Path);
            Assert.Equal("gpt-5.4-mini", (string?)request.Body!["model"]);
            Assert.Equal(stream, request.Stream);
            if (route == Ui) return FixtureHost.Reply(request);
            if (route != Chat) return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":1,"response":{{result}} }""") : FixtureHost.Json(result);
            const string usage = """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}""";
            var answer = $$"""
                {"id":"chat_1","created":1,"model":"gpt-5.4-mini","prompt_filter_results":[],"choices":[{"index":0,"{{(stream ? "delta" : "message")}}":{"role":"assistant","content":"hello"},"finish_reason":"stop","content_filter_results":{} }],"usage":{{usage}} }
                """;
            return stream ? FixtureHost.Sse(answer, "[DONE]") : FixtureHost.Json(answer);
        }, probe);
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "skytells/gpt-5.4-mini", stream).ToJsonString(), Sky);
        var body = await GatewayTests.Success(response);
        if (route == Ui) Assert.Contains("hello", body);
        else
        {
            Assert.Contains(route == Chat ? "content_filter_results" : "content_filters", body);
            if (route == Chat) Assert.Contains("prompt_filter_results", body);
            var usage = await probe.Read();
            Assert.Equal(0.00001815m, usage.Cost);
        }
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData("/v1/embeddings", "input")]
    [InlineData("/api/embeddings", "values")]
    public async Task Skytells_embeds_a_caller_supplied_namespace(string route, string input)
    {
        var probe = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("private/vector", (string?)request.Body!["model"]);
            Assert.Equal("hello", (string?)request.Body["input"]![0]);
            return FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.25,0.75]}],"usage":{"prompt_tokens":5,"total_tokens":5}}""");
        }, probe);
        using var response = await host.PostAsync(route, $$"""{"model":"skytells/private/vector","{{input}}":["hello"]}""", Sky);
        Assert.Contains("0.25", await GatewayTests.Success(response));
        var usage = await probe.Read();
        Assert.Equal(5L, usage.InputTokens);
        Assert.Null(usage.Cost);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Ui, true)]
    public async Task Lahja_keeps_suffix_and_header_and_counts_final_usage(string route, bool stream)
    {
        var probe = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal("google/gemma-4-31b-it:arabic", (string?)request.Body!["model"]);
            Assert.Equal("lev", request.Headers["X-Arabic-Dialect"]);
            if (stream) Assert.True((bool?)request.Body["stream_options"]?["include_usage"]);
            const string usage = """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}""";
            return stream ? FixtureHost.Sse(
                """{"id":"c","model":"google/gemma-4-31b-it:arabic-lev","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
                $$"""{"id":"c","model":"google/gemma-4-31b-it:arabic-lev","choices":[],"usage":{{usage}} }""", "[DONE]")
                : FixtureHost.Json($$"""{"id":"c","model":"google/gemma-4-31b-it:arabic-lev","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{{usage}} }""");
        }, probe);
        var payload = GatewayTests.Request(route, "lahja/google/gemma-4-31b-it:arabic", stream);
        if (stream && route == Chat) payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var response = await host.PostAsync(route, payload.ToJsonString(), Lahja, ("X-Arabic-Dialect", "lev"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        if (route == Chat) Assert.Contains("lahja/google/gemma-4-31b-it:arabic-lev", body);
        var row = await probe.Read();
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(3L, row.OutputTokens);
        Assert.Null(row.Cost);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Ui)]
    [InlineData("/v1/messages")]
    [InlineData("/v1/responses")]
    public async Task Tegeurin_uses_sync_chat_and_never_treats_units_as_money(string route)
    {
        var probe = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal("tegeurin-chat", (string?)request.Body!["model"]);
            Assert.False((bool?)request.Body["stream"]);
            Assert.Null(request.Body["stream_options"]);
            if (route == Chat)
            {
                Assert.Equal(240, (int?)request.Body["max_tokens"]);
                Assert.Contains("image_url", request.RawBody);
            }
            return FixtureHost.Json("""
                {"model":"tegeurin-chat","choices":[{"index":0,"message":{"role":"assistant","content":"hello"}}],
                 "usage":{"input_tokens":52,"output_tokens":128},"units_charged":"0.436"}
                """);
        }, probe);
        var payload = route == Chat ? """
            {"model":"tegeurinai/tegeurin-chat","max_completion_tokens":240,"messages":[{"role":"user","content":[
             {"type":"image_url","image_url":{"url":"https://example.org/a.jpg"}},{"type":"text","text":"describe"}]}]}
            """ : GatewayTests.Request(route, "tegeurinai/tegeurin-chat", route == Ui).ToJsonString();
        using var response = await host.PostAsync(route, payload, Tegeurin);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        if (route == Chat)
        {
            Assert.Contains("units_charged", body);
            Assert.Contains("input_tokens", body);
        }
        var row = await probe.Read();
        Assert.Equal(52L, row.InputTokens);
        Assert.Equal(128L, row.OutputTokens);
        Assert.Null(row.Cost);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Lahja_preserves_cold_start_retry_delay_without_retrying()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            var error = FixtureHost.Json("""{"error":{"message":"The model is warming up.","type":"service_unavailable","code":503}}""", HttpStatusCode.ServiceUnavailable);
            error.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return error;
        });
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "lahja/google/gemma-4-31b-it", false).ToJsonString(), Lahja);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(120), response.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Tegeurin_rejects_unverified_streaming_locally()
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "tegeurinai/tegeurin-chat", true).ToJsonString(), Tegeurin);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Tegeurin_speech_returns_audio_without_a_model_field()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Null(request.Body!["model"]);
            Assert.Equal("dana", (string?)request.Body["voice"]);
            Assert.Equal("hello", (string?)request.Body["input"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"tegeurinai/tegeurin-voice","text":"hello","voice":"dana","language":"en"}""", Tegeurin);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        Assert.Equal("en", (string?)Assert.Single(host.Requests).Body!["language"]);
        using var chat = await host.PostAsync(Ui, """
            {"model":"tegeurinai/tegeurin-voice","providerMetadata":{"tegeurinai":{"voice":"dana"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, Tegeurin);
        Assert.Contains("synthesize_speech", await GatewayTests.Success(chat));
    }

    [Fact]
    public async Task Tegeurin_transcription_chat_uses_file_input_and_keeps_native_results()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.DoesNotContain("tegeurin-listen", request.RawBody);
            Assert.Contains("verbose_json", request.RawBody);
            return FixtureHost.Json("""
                {"text":"hello","duration":1.23,"segments":[{"start":0.0,"end":1.2,"language":"en","text":"hello"}],
                 "usage":{"audio_seconds":1.23},"units_charged":"0.102"}
                """);
        });
        using var chat = await host.PostAsync(Ui, """
            {"model":"tegeurinai/tegeurin-listen","messages":[{"id":"u","role":"user","parts":[
             {"type":"file","filename":"clip.wav","mediaType":"audio/wav","url":"data:audio/wav;base64,YWJjZGVmZ2g="}]}]}
            """, Tegeurin);
        var frames = await GatewayTests.Success(chat);
        Assert.Contains("transcribe_audio", frames);
        Assert.Contains("hello", frames);
        Assert.Contains("units_charged", frames);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Tegeurin_preserves_caption_formats_speakers_and_audio_usage_without_sending_aliases()
    {
        await using var host = await Start(request =>
        {
            Assert.DoesNotContain("name=model", request.RawBody);
            Assert.DoesNotContain("tegeurin-", request.RawBody);
            Assert.Contains("name=file", request.RawBody);
            if (request.Path == "/v1/audio/transcriptions")
            {
                Assert.Contains("name=punctuate", request.RawBody);
                Assert.Contains("false", request.RawBody);
                Assert.Contains("vtt", request.RawBody);
                return new(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n", System.Text.Encoding.UTF8, "text/vtt") };
            }
            Assert.Equal("/v1/audio/diarization", request.Path);
            Assert.Contains("name=num_speakers", request.RawBody);
            return FixtureHost.Json("""
                {"language":"kk","duration":14.2,"speakers":["S1","S2"],"segments":[{"speaker":"S1","start":0.3,"end":3.9,"text":"hello"},
                 {"speaker":"S2","start":4,"end":5,"text":"there"}],"usage":{"audio_seconds":14.2},"units_charged":"1.183"}
                """);
        });
        using var form = new MultipartFormDataContent
        {
            { new StringContent("tegeurinai/tegeurin-listen"), "model" }, { new StringContent("false"), "punctuate" },
            { new StringContent("vtt"), "response_format" }, { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav" }
        };
        using var captions = await host.PostFormAsync("/v1/audio/transcriptions", form, Tegeurin);
        Assert.Equal("WEBVTT\n", await GatewayTests.Success(captions));
        using var diarization = await host.PostAsync("/api/transcriptions", """
            {"model":"tegeurinai/tegeurin-diarization","audio":"AQID","mediaType":"audio/wav","providerOptions":{"tegeurinai":{"num_speakers":2}}}
            """, Tegeurin);
        var result = JsonNode.Parse(await GatewayTests.Success(diarization))!;
        Assert.Equal("hello there", (string?)result["text"]);
        Assert.Equal(14.2, (double?)result["usage"]!["audio_seconds"]);
        var native = result["providerMetadata"]!["tegeurinai"]!;
        Assert.Equal("S2", (string?)native["segments"]![1]!["speaker"]);
        Assert.Equal("1.183", (string?)native["units_charged"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(2, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> inference, UsageProbe? probe = null)
        => FixtureHost.StartAsync(request =>
        {
            if (request.Host == "api.skytells.ai" && request.Path == "/v1/models")
            {
                Assert.Equal("GET", request.Method);
                Assert.Equal(Sky.Item2, request.Headers["x-api-key"]);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return FixtureHost.Json(Models);
            }
            var key = request.Host switch
            {
                "api.skytells.ai" => Sky.Item2, "tegeurin.kz" => Tegeurin.Item2, "api.lahja.dev" => Lahja.Item2,
                _ => throw new InvalidOperationException(request.Host)
            };
            Assert.Equal("Bearer " + key, request.Headers["Authorization"]);
            return inference(request);
        }, services =>
        {
            services.AddSkytells().AddTegeurinAI().AddLahja();
            if (probe is null) return;
            services.AddSingleton<IUsageWriter>(probe);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", "11111111-1111-4111-8111-111111111111"),
                new("oid", "55555555-5555-4555-8555-555555555555")], "test"));
            return next(context);
        }), additionalHttpClients: ["skytells", "tegeurinai", "lahja"]);

    private sealed class UsageProbe : IUsageWriter
    {
        private readonly TaskCompletionSource<UsageRecord> record = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<UsageRecord> Read() => record.Task.WaitAsync(TimeSpan.FromSeconds(5));
        public Task WriteAsync(UsageRecord usage, CancellationToken cancellationToken)
        {
            record.TrySetResult(usage);
            return Task.CompletedTask;
        }
    }
}
