using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.DecisionsAPI;
using Streaik.Providers.Tako;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class UsageTelemetryTests
{
    private const string Tenant = "11111111-1111-4111-8111-111111111111";
    private const string ObjectId = "55555555-5555-4555-8555-555555555555";
    private const string Model = "openrouter/vendor/model";
    private const string Result = """{"id":"resp","model":"vendor/model","status":"completed","object":"response","created_at":1700000000,"output":[],"usage":{"input_tokens":2,"output_tokens":6,"total_tokens":8,"cost":0.125}}""";
    private const string GoogleUsage = """{"total_input_tokens":100,"total_output_tokens":30,"total_cached_tokens":20,"total_tool_use_tokens":7,"total_thought_tokens":10,"total_tokens":147,"unknown":{"items":[{"count":3},null]}}""";
    private static readonly (string, string) GoogleKey = ("X-Google-Key", "fixture");

    [Fact]
    public async Task Extraction_records_usage_even_when_answers_are_invalid()
    {
        var writer = new TestWriter();
        await using var host = await Start(writer, () => FixtureHost.Json(Result));
        using var response = await host.PostAsync("/api/extractions", """
            {"model":"openai/gpt-5","state":[{"type":"text","text":"private"}],"fields":{"x":{"type":"text"}}}
            """, ("X-OpenAI-Key", "fixture"));
        Assert.Equal(System.Net.HttpStatusCode.BadGateway, response.StatusCode);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("/api/extractions", row.Endpoint);
        Assert.Equal(2L, row.InputTokens);
        Assert.Equal(6L, row.OutputTokens);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(row));
    }

    [Theory]
    [InlineData("indierouter", "/v1/chat/completions", false)]
    [InlineData("indierouter", "/v1/chat/completions", true)]
    [InlineData("indierouter", "/v1/messages", false)]
    [InlineData("indierouter", "/v1/messages", true)]
    [InlineData("indierouter", "/v1/responses", false)]
    [InlineData("indierouter", "/v1/responses", true)]
    [InlineData("indierouter", "/api/chat", true)]
    [InlineData("keiinference", "/v1/chat/completions", false)]
    [InlineData("keiinference", "/v1/chat/completions", true)]
    [InlineData("keiinference", "/api/chat", true)]
    public async Task IndieRouter_estimates_cached_input_and_Kei_keeps_cost_unset(string provider, string route, bool stream)
    {
        const string chatUsage = """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2},"cost":7}""";
        const string responseUsage = """{"input_tokens":8,"output_tokens":3,"total_tokens":11,"input_tokens_details":{"cached_tokens":2}}""";
        const string responseResult = $$"""{"id":"resp_cost","object":"response","created_at":1,"model":"upstream-revision","status":"completed","output":[],"usage":{{responseUsage}} }""";
        var indie = provider == "indierouter";
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            "/v1/chat/completions" when r.Stream => FixtureHost.Sse("""
                {"id":"cc_cost","object":"chat.completion.chunk","created":1,"model":"upstream-revision","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}
                """, $$"""{"id":"cc_cost","object":"chat.completion.chunk","created":1,"model":"upstream-revision","choices":[],"usage":{{chatUsage}} }""", "[DONE]"),
            "/v1/chat/completions" => FixtureHost.Json($$"""
                {"id":"cc_cost","object":"chat.completion","created":1,"model":"upstream-revision","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{{chatUsage}} }
                """),
            "/v1/responses" when r.Stream => FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":1,"response":{{responseResult}} }"""),
            "/v1/responses" => FixtureHost.Json(responseResult),
            _ => FixtureHost.Reply(r)
        }, services =>
        {
            services.AddIndieRouter().AddKeiInference();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }), additionalHttpClients: ["indierouter", "keiinference"]);
        var model = indie ? "deepseek-v4.1-flash" : "key-entitled-combo";
        using var response = await host.PostAsync(route, GatewayTests.Request(route, $"{provider}/{model}", stream).ToJsonString(),
            ($"X-{provider}-Key", "telemetry-fixture"));
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal(provider, row.Provider);
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(3L, row.OutputTokens);
        Assert.Equal(indie ? 0.0000021724m : (decimal?)null, row.Cost);
        if (route == "/api/chat")
        {
            var metadata = ReadLastFrame(body).GetProperty("messageMetadata").GetProperty("providerMetadata");
            if (indie) Assert.Equal(row.Cost, metadata.GetProperty("gateway").GetProperty("cost").GetDecimal());
            else Assert.False(metadata.TryGetProperty("gateway", out var gateway) && gateway.TryGetProperty("cost", out _));
        }
        Assert.Single(writer.Rows);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/api/chat", true)]
    public async Task Faur_records_cached_usage_and_estimated_cost_once(string route, bool stream)
    {
        const string model = "deepseek/deepseek-v4-flash-0731";
        const string usage = """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}""";
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(request => request.Stream ? FixtureHost.Sse($$"""
            {"id":"cc_cost","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}
            """, $$"""
            {"id":"cc_cost","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[],"usage":{{usage}} }
            """, "[DONE]") : FixtureHost.Json($$"""
            {"id":"cc_cost","object":"chat.completion","created":1,"model":"{{model}}","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{{usage}} }
            """), services =>
        {
            services.AddFaurInfer();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }), additionalHttpClients: ["faurinfer"]);

        var request = GatewayTests.Request(route, $"faurinfer/{model}", stream);
        var sdk = route == "/api/chat";
        if (sdk) request["providerMetadata"] = JsonNode.Parse("""{"faurinfer":{"native_extra":42}}""");
        else if (stream) request["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var response = await host.PostAsync(route, request.ToJsonString(), ("X-FaurInfer-Key", "fixture"));
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal("faurinfer", row.Provider);
        Assert.Equal(model, row.Model);
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(3L, row.OutputTokens);
        if (!sdk) Assert.Equal(2, row.Usage.GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        Assert.Equal(0.00000168m, row.Cost);
        Assert.Single(writer.Rows);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", upstream.Path);
        if (stream) Assert.True((bool?)upstream.Body?["stream_options"]?["include_usage"]);
        if (sdk)
        {
            Assert.Equal(42, (int?)upstream.Body?["native_extra"]);
            var metadata = ReadLastFrame(body).GetProperty("messageMetadata").GetProperty("providerMetadata");
            Assert.Equal(row.Cost, metadata.GetProperty("gateway").GetProperty("cost").GetDecimal());
            Assert.Equal(2, metadata.GetProperty("faurinfer").GetProperty("usage").GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
        }
    }

    [Theory]
    [InlineData("/api/decisions", "decisionsapi")]
    [InlineData("/v1/decisions", "decisionsapi")]
    [InlineData("/v1/responses", "tako")]
    [InlineData("/api/chat", "tako")]
    [InlineData("/v1/chat/completions", "tako")]
    public async Task Records_Tako_and_Decisions_API_reported_costs_once(string route, string provider)
    {
        var writer = new TestWriter();
        var decisions = provider == "decisionsapi";
        var tokens = route == "/api/decisions";
        var decisionBody = JsonNode.Parse("""
            {"code":0,"data":{"creditsUsed":15,"result":{"model":"parallel/decisions-fast","answers":{"pass":{"type":"noul","noul":0.6}},"usage":{"input_tokens":8,"output_tokens":2}}}}
            """)!;
        if (!tokens) decisionBody["data"]!["result"]!.AsObject().Remove("usage");
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(decisions ? decisionBody.ToJsonString() : """
            {"request_id":"req_search","cards":[],"usage":{"total_cost_usd":0.002,"compute":{"cost_usd":0.002}}}
            """), services =>
        {
            services.AddDecisionsApi().AddTako();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }), additionalHttpClients: ["tako", "decisionsapi"]);
        var request = route == "/api/decisions" ? """
            {"model":"decisionsapi/parallel/decisions-fast","state":[{"type":"text","text":"Evidence"}],"questions":{"pass":{"type":"boolean","instructions":"Does it pass?"}}}
            """ : decisions ? """
            {"model":"decisionsapi/parallel/decisions-fast","input":"Evidence","questions":[{"name":"pass","type":"predicate","instructions":"Does it pass?"}]}
            """ : GatewayTests.Request(route, "tako/search", stream: route != "/v1/responses").ToJsonString();
        using var response = await host.PostAsync(route, request, ($"X-{provider}-Key", "telemetry-fixture"));
        await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(provider, row.Provider);
        Assert.Equal(decisions ? 0.0015m : 0.002m, row.Cost);
        Assert.Equal(tokens ? 8L : (long?)null, row.InputTokens);
        Assert.Equal(tokens ? 2L : (long?)null, row.OutputTokens);
        Assert.Single(writer.Rows);
    }

    [Theory]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/api/chat", true)]
    public async Task RecordsOnlyEndpointUsageAndKnownCost(string route, bool stream)
    {
        var writer = new TestWriter();
        await using var host = await Start(writer, () => stream ? FixtureHost.Sse(
            $$"""{"type":"response.created","sequence_number":0,"response":{{Result}}}""",
            $$"""{"type":"response.completed","sequence_number":1,"response":{{Result}}}""") : FixtureHost.Json(Result));
        using var response = await host.PostAsync(route + "?ignore=this", GatewayTests.Request(route, Model, stream).ToJsonString(),
            ("X-OpenRouter-Key", "fixture"), ("x-streaik-client-name", "Team Chat (web)"));
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal($"entra:{Tenant}:{ObjectId}", row.UserId);
        Assert.Equal("Team Chat (web)", row.ClientName);
        Assert.DoesNotContain("X-Streaik-Client-Name", Assert.Single(host.Requests).Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("openrouter", row.Provider);
        Assert.Equal("vendor/model", row.Model);
        Assert.Equal(0.125m, row.Cost);
        Assert.Equal(2L, row.InputTokens);
        Assert.Equal(6L, row.OutputTokens);
        var wire = stream ? ReadLastFrame(body) : JsonSerializer.Deserialize<JsonElement>(body);
        if (route == "/api/chat")
        {
            var metadata = wire.GetProperty("messageMetadata");
            Assert.True(JsonElement.DeepEquals(metadata.GetProperty("usage"), row.Usage));
            Assert.True(metadata.GetProperty("providerMetadata").TryGetProperty("openrouter", out _));
            Assert.False(row.Usage.TryGetProperty("cost", out _));
        }
        else
        {
            var usage = (stream ? wire.GetProperty("response") : wire).GetProperty("usage");
            Assert.True(JsonElement.DeepEquals(usage, row.Usage));
        }
        Assert.Single(writer.Rows);
    }

    [Theory]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/api/chat", true)]
    public async Task Anthropic_cache_tokens_are_counted_once_without_rewriting_native_usage(string route, bool stream)
    {
        const string model = "claude-haiku-5-5";
        const string usage = """{"input_tokens":2,"cache_creation_input_tokens":12962,"cache_read_input_tokens":115202,"output_tokens":1465}""";
        var writer = new TestWriter();
        await using var host = await Start(writer, () => stream ? FixtureHost.Sse(
            $$"""{"type":"message_start","message":{"id":"msg_usage","type":"message","model":"{{model}}","role":"assistant","content":[],"usage":{{usage}}} }""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"OK"}}""",
            """{"type":"content_block_stop","index":0}""",
            $$"""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{{usage}} }""",
            """{"type":"message_stop"}""") : FixtureHost.Json($$"""
                {"id":"msg_usage","type":"message","model":"{{model}}","role":"assistant","content":[{"type":"text","text":"OK"}],"stop_reason":"end_turn","usage":{{usage}} }
                """));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, $"anthropic/{model}", stream).ToJsonString(),
            ("X-Anthropic-Key", "fixture"), ("anthropic-version", "2023-06-01"));
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(128_166L, row.InputTokens);
        Assert.Equal(1465L, row.OutputTokens);
        if (route == "/api/chat")
        {
            var metadata = ReadLastFrame(body).GetProperty("messageMetadata");
            Assert.True(JsonElement.DeepEquals(row.Usage, metadata.GetProperty("usage")));
            Assert.Equal(128_166, row.Usage.GetProperty("promptTokens").GetInt32());
            Assert.Equal(129_631, row.Usage.GetProperty("totalTokens").GetInt32());
            var provider = metadata.GetProperty("providerMetadata");
            AssertNativeUsage(provider.GetProperty("anthropic").GetProperty("usage"));
            Assert.Equal(0.00350497m, row.Cost);
            Assert.Equal(row.Cost, provider.GetProperty("gateway").GetProperty("cost").GetDecimal());
        }
        else if (route == "/v1/messages")
        {
            AssertNativeUsage(row.Usage);
            var native = stream
                ? GatewayTests.Part(body, "message_start")["message"]!["usage"]!.ToJsonString()
                : JsonSerializer.Deserialize<JsonElement>(body).GetProperty("usage").GetRawText();
            AssertNativeUsage(JsonSerializer.Deserialize<JsonElement>(native));
        }
        else
        {
            Assert.Equal(128_166, row.Usage.GetProperty("input_tokens").GetInt32());
            var details = row.Usage.GetProperty("input_tokens_details");
            Assert.Equal(12_962, details.GetProperty("cache_write_tokens").GetInt32());
            Assert.Equal(115_202, details.GetProperty("cached_tokens").GetInt32());
        }
        Assert.Single(writer.Rows);

        static void AssertNativeUsage(JsonElement value)
        {
            Assert.Equal(2, value.GetProperty("input_tokens").GetInt32());
            Assert.Equal(12_962, value.GetProperty("cache_creation_input_tokens").GetInt32());
            Assert.Equal(115_202, value.GetProperty("cache_read_input_tokens").GetInt32());
            Assert.Equal(1465, value.GetProperty("output_tokens").GetInt32());
        }
    }

    [Fact]
    public async Task No_client_header_or_unusable_client_name_does_not_drop_usage()
    {
        const string route = "/v1/responses";
        (string Name, string Value)[][] headers = [[], [("X-Streaik-Client-Name", new string('x', 2049))]];
        foreach (var metadata in headers)
        {
            var writer = new TestWriter();
            await using var host = await Start(writer, () => FixtureHost.Json(Result));
            using var response = await host.PostAsync(route, GatewayTests.Request(route, Model, false).ToJsonString(),
                [("X-OpenRouter-Key", "fixture"), .. metadata]);
            await GatewayTests.Success(response);
            Assert.Null((await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5))).ClientName);
        }
    }

    [Theory]
    [InlineData("/api/chat", true, false)]
    [InlineData("/api/chat", true, true)]
    [InlineData("/v1/responses", true, false)]
    [InlineData("/v1/responses", false, false)]
    [InlineData("/v1/messages", true, false)]
    [InlineData("/v1/messages", false, false)]
    public async Task Google_Interactions_records_original_usage_without_changing_client_usage(string route, bool stream, bool cumulativeOnly)
    {
        const string model = "google/gemini-3.8-flash";
        var terminalUsage = cumulativeOnly ? "{}" : GoogleUsage;
        var cumulativeUsage = cumulativeOnly ? GoogleUsage : """{"total_input_tokens":1,"total_output_tokens":1}""";
        var result = $$$"""{"id":"private-run","status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"OK"}]}],"usage":{{{terminalUsage}}}}""";
        var writer = new TestWriter();
        await using var host = await Start(writer, () => stream ? FixtureHost.Sse(
            """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"OK"}}""",
            $$$"""{"event_type":"interaction.completed","interaction":{{{result}}},"metadata":{"total_usage":{{{cumulativeUsage}}}}}""") : FixtureHost.Json(result), liveProviders: true);
        using var response = await host.PostAsync(route, GatewayTests.Request(route, model, stream).ToJsonString(), GoogleKey);
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal($"entra:{Tenant}:{ObjectId}", row.UserId);
        Assert.Equal("gemini-3.8-flash", row.Model);
        Assert.Equal(107L, row.InputTokens);
        Assert.Equal(40L, row.OutputTokens);
        Assert.Equal(GoogleUsage, row.Usage.GetRawText());
        Assert.Equal("/v1beta/interactions", Assert.Single(host.Requests).Path);
        Assert.DoesNotContain("unknown", body);
        if (route == "/api/chat")
        {
            var metadata = ReadLastFrame(body).GetProperty("messageMetadata");
            Assert.Equal(107, metadata.GetProperty("usage").GetProperty("promptTokens").GetInt32());
            Assert.Equal(40, metadata.GetProperty("usage").GetProperty("completionTokens").GetInt32());
            Assert.Equal(metadata.GetProperty("providerMetadata").GetProperty("gateway").GetProperty("cost").GetDecimal(), row.Cost);
        }
        Assert.Single(writer.Rows);
    }

    private const string GoogleAudioUsage = """
        {"total_input_tokens":100,"total_output_tokens":10,"total_thought_tokens":5,"total_tokens":115,"total_cached_tokens":25,
        "input_tokens_by_modality":[{"modality":"audio","tokens":80},{"modality":"text","tokens":20}],
        "cached_tokens_by_modality":[{"modality":"audio","tokens":20},{"modality":"text","tokens":5}],
        "output_tokens_by_modality":[{"modality":"text","tokens":10}],"future":{"native":true}}
        """;

    [Theory]
    [InlineData("gemini-3.8-flash", "standard", "priority", "0.00022875")]
    [InlineData("gemini-3.8-flash", "flex", null, "0.000114375")]
    [InlineData("gemini-3.6-flash", "priority", "flex", "0.00041175")]
    [InlineData("gemini-3.6-flash", "flex", null, "0.000114375")]
    [InlineData("gemini-3.5-flash-lite", "flex", null, "0.0000305")]
    [InlineData("gemini-3.5-flash-lite", "priority", null, "0.00010925")]
    [InlineData("gemini-3.1-flash-lite", "standard", null, "0.000057375")]
    [InlineData("gemini-3.1-flash-lite", "priority", null, "0.000103275")]
    [InlineData("gemini-3-flash-preview", "flex", null, "0.0000585")]
    [InlineData("gemini-2.5-flash-lite", "flex", null, "0.0000134")]
    [InlineData("gemini-4-carbon", "contributor", null, "0.0003025")]
    [InlineData("gemini-3.8-flash", "batch", null, null)]
    [InlineData("gemini-3.8-flash", "future-tier", "standard", null)]
    [InlineData("gemini-3.8-flash", null, "flex", "0.000114375")]
    [InlineData("gemini-3.8-flash", null, null, "0.00022875")]
    public async Task Google_transcription_records_native_usage_and_prices_the_effective_tier(string model, string? tier, string? requested, string? cost)
    {
        var stats = await GoogleTranscript(model, GoogleAudioUsage, tier, requested);
        Assert.Equal(cost is null ? null : decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture), stats.Cost);
        Assert.Equal(100L, stats.InputTokens);
        Assert.Equal(15L, stats.OutputTokens);
    }

    [Theory]
    [InlineData("gemini-3.1-pro-preview", "standard", 200_000, "0.400135")]
    [InlineData("gemini-3.1-pro-preview", "standard", 200_001, "0.800184")]
    [InlineData("gemini-3.1-pro-preview-customtools", "flex", 200_001, "0.400097")]
    [InlineData("gemini-3.1-pro-preview-customtools", "priority", 200_001, "1.4403312")]
    public async Task Google_transcription_uses_full_prompt_including_cache_for_context_boundary(string model, string tier, int prompt, string cost)
    {
        var usage = $$"""{"total_input_tokens":{{prompt}},"total_cached_tokens":25,"total_output_tokens":10,"total_thought_tokens":5}""";
        var stats = await GoogleTranscript(model, usage, tier);
        Assert.Equal(decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture), stats.Cost);
    }

    [Theory]
    [InlineData("gemini-3.1-flash-lite", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10}", null)]
    [InlineData("gemini-3.1-flash-lite", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"total_cached_tokens\":25,\"input_tokens_by_modality\":[{\"modality\":\"AUDIO\",\"tokens\":80},{\"modality\":\"TEXT\",\"tokens\":20}]}", null)]
    [InlineData("gemini-3.8-flash", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"total_thought_tokens\":5,\"total_tokens\":110}", null)]
    [InlineData("gemini-3.8-flash", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"total_tool_use_tokens\":2}", null)]
    [InlineData("gemini-3.8-flash", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"total_cache_write_tokens\":2}", null)]
    [InlineData("gemini-3.8-flash", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"grounding_tool_count\":[{\"type\":\"google_search\",\"count\":1}]}", null)]
    [InlineData("gemini-3.8-flash", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"output_tokens_by_modality\":[{\"modality\":\"audio\",\"tokens\":10}]}", null)]
    [InlineData("gemini-transcribe-1", "standard", "{\"total_input_tokens\":100}", null)]
    [InlineData("gemini-transcribe-1", "flex", "{\"total_input_tokens\":100,\"total_output_tokens\":10}", null)]
    [InlineData("gemini-transcribe-1", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10}", "0.0002")]
    [InlineData("gemini-3.5-transcribe", "standard", "{\"total_input_tokens\":100,\"total_output_tokens\":10,\"total_thought_tokens\":5}", "0.00038")]
    public async Task Google_transcription_does_not_invent_rates_or_counters(string model, string tier, string usage, string? cost)
    {
        var stats = await GoogleTranscript(model, usage, tier);
        Assert.Equal(cost is null ? null : decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture), stats.Cost);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Google_audio_chat_prices_terminal_native_usage_without_falling_back_to_text_rates(bool complete, bool terminalUsage)
    {
        var usage = complete ? GoogleAudioUsage : """{"total_input_tokens":100,"total_output_tokens":10,"total_tokens":110}""";
        // SSE fixture payloads are one data line per event.
        var wireUsage = JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(usage));
        var writer = new TestWriter();
        await using var host = await Start(writer, () => terminalUsage ? FixtureHost.Sse(
                """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"Hello"}}""",
                $$$"""{"event_type":"interaction.completed","interaction":{"status":"completed","service_tier":"standard","usage":{}},"metadata":{"total_usage":{{{wireUsage}}}}}""")
            : FixtureHost.Sse(
                $$$"""{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"Hello"},"metadata":{"total_usage":{{{wireUsage}}}}}""",
                """{"event_type":"interaction.completed","interaction":{"status":"completed","service_tier":"standard","usage":{}}}"""),
            liveProviders: true);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"google/gemini-3.1-flash-lite","messages":[{"id":"u","role":"user","parts":[
            {"type":"text","text":"Transcribe this clip"},{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, GoogleKey);
        var body = await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var expected = complete && terminalUsage ? 0.000057375m : (decimal?)null;
        Assert.Equal(expected, row.Cost);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(usage), row.Usage));
        var finish = ReadLastFrame(body).GetProperty("messageMetadata");
        var clientCost = finish.TryGetProperty("providerMetadata", out var metadata) && metadata.TryGetProperty("gateway", out var gateway)
            && gateway.TryGetProperty("cost", out var amount) ? amount.GetDecimal() : (decimal?)null;
        Assert.Equal(expected, clientCost);
        Assert.Single(writer.Rows);
    }

    [Fact]
    public async Task Google_multipart_transcription_keeps_its_response_shape_and_still_records_cost()
    {
        var writer = new TestWriter();
        await using var host = await Start(writer, () => FixtureHost.Json($$$"""
            {"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Hello"}]}],"usage":{{{GoogleAudioUsage}}}}
            """), liveProviders: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("google/gemini-3.8-flash"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, GoogleKey);
        var body = JsonSerializer.Deserialize<JsonElement>(await GatewayTests.Success(response));
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Hello", Assert.Single(body.EnumerateObject()).Value.GetString());
        Assert.Equal("/v1/audio/transcriptions", row.Endpoint);
        Assert.Equal(0.00022875m, row.Cost);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(GoogleAudioUsage), row.Usage));
        Assert.Single(writer.Rows);
    }

    private static async Task<UsageRecord> GoogleTranscript(string model, string usage, string? tier, string? requested = null)
    {
        var writer = new TestWriter();
        var tierField = tier is null ? "" : $", \"service_tier\":\"{tier}\"";
        await using var host = await Start(writer, () => FixtureHost.Json($$$"""
            {"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Hello"}]}],"usage":{{{usage}}}{{{tierField}}}}
            """), liveProviders: true);
        var request = new { model = "google/" + model, audio = "AQID", mediaType = "audio/wav",
            providerOptions = new { google = requested is null ? new Dictionary<string, string>() : new() { ["service_tier"] = requested } } };
        using var response = await host.PostAsync("/api/transcriptions", JsonSerializer.Serialize(request), GoogleKey);
        var body = JsonSerializer.Deserialize<JsonElement>(await GatewayTests.Success(response));
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("/api/transcriptions", row.Endpoint);
        Assert.Equal(model, row.Model);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(usage), row.Usage));
        Assert.True(JsonElement.DeepEquals(row.Usage, body.GetProperty("usage")));
        var clientCost = body.GetProperty("providerMetadata").TryGetProperty("gateway", out var gateway)
            ? gateway.GetProperty("cost").GetDecimal() : (decimal?)null;
        Assert.Equal(row.Cost, clientCost);
        Assert.Single(writer.Rows);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1beta/interactions", upstream.Path);
        Assert.Equal(requested, (string?)upstream.Body?["service_tier"]);
        return row;
    }

    [Theory]
    [InlineData("/api/speech", "lyria-4", 10, true)]
    [InlineData("/api/speech/stream", "lyria-3.5", 8, true)]
    [InlineData("/api/speech", "lyria-3.5", 8, false)]
    [InlineData("/api/speech/stream", "lyria-4", 10, false)]
    [InlineData("/api/chat", "lyria-3.5", 8, true)]
    public async Task Lyria_Interactions_returns_fixed_cost_and_records_only_reported_usage(string route, string model, int cents, bool includeUsage)
    {
        var writer = new TestWriter();
        // Audio payload is a fixture marker, not a recording.
        var payload = """{"status":"completed","steps":[{"type":"model_output","content":[{"type":"audio","mime_type":"audio/mpeg","data":"SUQz"}]}]"""
            + (includeUsage ? ",\"usage\":" + GoogleUsage : "") + "}";
        var request = route switch
        {
            "/api/chat" => GatewayTests.Request(route, "google/" + model, true).ToJsonString(),
            "/api/speech/stream" => $$"""{"model":"google/{{model}}","text":[{"type":"text","text":"fixture"}]}""",
            _ => $$"""{"model":"google/{{model}}","text":"fixture"}"""
        };
        await using (var host = await Start(writer, () => FixtureHost.Json(payload), liveProviders: true))
        using (var response = await host.PostAsync(route, request, GoogleKey))
        {
            var body = await GatewayTests.Success(response);
            var wire = route == "/api/speech" ? JsonSerializer.Deserialize<JsonElement>(body) : ReadLastFrame(body);
            if (route == "/api/chat") wire = wire.GetProperty("messageMetadata");
            var metadata = wire.GetProperty("providerMetadata");
            Assert.Equal(cents / 100m, metadata.GetProperty("gateway").GetProperty("cost").GetDecimal());
            Assert.Equal("/v1beta/interactions", Assert.Single(host.Requests).Path);
            if (includeUsage)
            {
                var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(GoogleUsage, row.Usage.GetRawText());
                Assert.Equal(cents / 100m, row.Cost);
                Assert.Single(writer.Rows);
            }
        }
        if (!includeUsage) Assert.Empty(writer.Rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lyria_4_chat_records_native_GenerateContent_usage_only_when_reported(bool includeUsage)
    {
        const string route = "/api/chat";
        const string usage = """{"promptTokenCount":8,"candidatesTokenCount":0,"modalityDetails":[{"modality":"AUDIO"}]}""";
        var writer = new TestWriter();
        var payload = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"thoughtSignature":"c2ln","inlineData":{"mimeType":"audio/mpeg","data":"SUQz"}}]}}]"""
            + (includeUsage ? ",\"usageMetadata\":" + usage : "") + "}";
        await using (var host = await Start(writer, () => FixtureHost.Json(payload), liveProviders: true))
        using (var response = await host.PostAsync(route, GatewayTests.Request(route, "google/lyria-4", true).ToJsonString(), GoogleKey))
        {
            var metadata = ReadLastFrame(await GatewayTests.Success(response)).GetProperty("messageMetadata");
            Assert.Equal(0.10m, metadata.GetProperty("providerMetadata").GetProperty("gateway").GetProperty("cost").GetDecimal());
            if (includeUsage)
            {
                var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(usage, row.Usage.GetRawText());
                Assert.Equal(8L, row.InputTokens);
                Assert.Equal(0L, row.OutputTokens);
                Assert.Equal(0.10m, row.Cost);
                Assert.Single(writer.Rows);
            }
            else Assert.True(!metadata.TryGetProperty("usage", out var wireUsage) || wireUsage.ValueKind == JsonValueKind.Null);
        }
        if (!includeUsage) Assert.Empty(writer.Rows);
    }

    [Theory]
    [InlineData("/v1/decisions", "gemini-decision-1", "gemini-decision-1")]
    [InlineData("/api/decisions", "gemini-decision-2", "models/gemini-decision-2")]
    public async Task Google_decisions_return_and_record_the_same_input_only_cost(string route, string model, string reportedModel)
    {
        var writer = new TestWriter();
        await using var host = await Start(writer, () => FixtureHost.Json($$"""
            {"model":"{{reportedModel}}","usage":{"total_input_tokens":123,"total_output_tokens":0,"total_tokens":123},
             "answers":{"q0000":{"noul":0.8,"confidence":0.8} } }
            """), liveProviders: true);
        var request = route == "/api/decisions" ? $$"""
            {"model":"google/{{model}}","state":[{"type":"text","text":"evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Check"} } }
            """ : $$"""
            {"model":"google/{{model}}","input":"evidence","questions":[{"type":"predicate","instructions":"Check"}]}
            """;
        using var response = await host.PostAsync(route, request, ("x-google-key", "fixture"));
        var body = JsonSerializer.Deserialize<JsonElement>(await GatewayTests.Success(response));
        var cost = body.GetProperty("providerMetadata").GetProperty("gateway").GetProperty("cost").GetDecimal();
        Assert.Equal(0.0000123m, cost);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal("google", row.Provider);
        Assert.Equal(model, row.Model);
        Assert.Equal(123L, row.InputTokens);
        Assert.Equal(0L, row.OutputTokens);
        Assert.Equal(cost, row.Cost);
        Assert.Single(writer.Rows);
        Assert.Equal("/v1beta/decisions", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task CheaperInferenceUsesLedgerMeasurementsWithoutAddingNativeUsageChunks()
    {
        const string requestId = "6f1c2a9e-3b4d-4c5e-8f70-1a2b3c4d5e6f";
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v1/models") return FixtureHost.Json("""{"data":[]}""");
            if (request.Path == $"/v1/usage/requests?request_ids={requestId}")
                return FixtureHost.Json($$$"""
                    {"data":[{"request_id":"{{{requestId}}}","prompt_tokens":8,"completion_tokens":2,"total_tokens":10,"currency":"USD","billing":{"status":"settled","billed_cost_usd":"0.000007"}}]}
                    """);
            Assert.Equal("/v1/chat/completions", request.Path);
            var response = FixtureHost.Reply(request);
            response.Headers.Add("x-ci-request-id", requestId);
            return response;
        }, services =>
        {
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, cheapGrokEcoiaCheaperInference: true, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));
        using var result = await host.PostAsync("/v1/chat/completions", """
            {"model":"cheaperinference/text","stream":true,"messages":[{"role":"user","content":"test"}]}
            """, ("x-cheaperinference-key", "fixture"));
        var wire = await GatewayTests.Success(result);
        Assert.DoesNotContain("prompt_tokens", wire);
        Assert.Contains("[DONE]", wire);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0.000007m, row.Cost);
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(2L, row.OutputTokens);
    }

    [Fact]
    public async Task Fluence_poll_records_settled_cost_against_the_protected_model_without_inventing_tokens()
    {
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/videos" => FixtureHost.Json("""{"id":"video-1","status":"queued"}"""),
            "/v1/videos/video-1" => FixtureHost.Json("""
                {"id":"video-1","status":"completed","fluence":{"billing":{"status":"settled","charged_usd":"0.012"}}}
                """),
            "/v1/videos/video-1/content" => new HttpResponseMessage(System.Net.HttpStatusCode.Found)
                { Headers = { Location = new Uri("https://media.example/video.mp4") } },
            "/video.mp4" => new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) },
            _ => throw new InvalidOperationException(request.Path)
        }, services =>
        {
            services.AddStreaikReferences();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, fluenceMeetWaveSawtak: true, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));
        var key = ("x-fluence-key", "fluence-fixture");
        using var start = await host.PostAsync("/api/videos", """{"model":"fluence/vendor/video","prompt":"draw"}""", key);
        var operation = (string?)JsonNode.Parse(await GatewayTests.Success(start))!["operation"];
        using var poll = await host.GetAsync($"/api/videos/{operation}", key);
        Assert.Contains("0.012", await GatewayTests.Success(poll));
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("vendor/video", row.Model);
        Assert.Equal(.012m, row.Cost);
        Assert.Null(row.InputTokens);
        Assert.Null(row.OutputTokens);
        Assert.Single(writer.Rows);
    }

    [Fact]
    public async Task CheaperInferenceRecordsVideoCostOnceWithoutInventingTokens()
    {
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"video-1","status":"completed","videos":[{"b64_video":"AQID"}],"billing":{"status":"cached","billed_cost_usd":"0.000000","currency":"USD"}}
            """), services =>
        {
            services.AddStreaikReferences();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, cheapGrokEcoiaCheaperInference: true, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));
        var key = ("x-cheaperinference-key", "fixture");
        using var start = await host.PostAsync("/api/videos", """{"model":"cheaperinference/video","prompt":"draw","duration":4}""", key);
        var job = JsonSerializer.Deserialize<JsonElement>(await GatewayTests.Success(start));
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0m, row.Cost);
        Assert.Equal(1, row.Usage.GetProperty("generated_videos").GetInt32());
        Assert.Null(row.InputTokens);
        Assert.Null(row.OutputTokens);
        var operation = job.GetProperty("operation").GetString();
        for (var index = 0; index < 2; index++)
        {
            using var poll = await host.GetAsync($"/api/videos/{operation}", key);
            await GatewayTests.Success(poll);
        }
        Assert.Single(writer.Rows);
    }

    [Fact]
    public async Task PerplexityChatVideoRecordsExactlyOneChargeWithoutTokenUsage()
    {
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/orchestrator/v1/videos/generations", request.Path);
            return FixtureHost.Json("""{"id":"vidgen-1","object":"video.generation","data":[{"b64_json":"AQID","media_type":"video/mp4"}]}""");
        }, services =>
        {
            services.AddPerplexity();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["perplexity"], configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"perplexity/orchestrator/bytedance/seedance-2-5","messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"A paper boat"}]}]}
            """, ("x-perplexity-key", "fixture"));
        Assert.Contains("AQID", await GatewayTests.Success(response));
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(.9248m, row.Cost);
        Assert.Equal(1, row.Usage.GetProperty("generated_videos").GetInt32());
        Assert.Null(row.InputTokens);
        Assert.Null(row.OutputTokens);
        Assert.Single(writer.Rows);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task ZeroFilledUsageAndMissingIdentityAreNotRecorded()
    {
        var writer = new TestWriter();
        const string route = "/v1/responses";
        await using (var host = await Start(writer, () => FixtureHost.Json(Result), authenticated: false))
        using (var response = await host.PostAsync(route, GatewayTests.Request(route, Model, false).ToJsonString(), ("X-OpenRouter-Key", "fixture")))
            await GatewayTests.Success(response);

        await using (var host = await Start(writer, () => FixtureHost.Json(Result.Replace("\"input_tokens\":2,\"output_tokens\":6,\"total_tokens\":8", "\"input_tokens\":0,\"output_tokens\":0,\"total_tokens\":0"))))
        using (var response = await host.PostAsync(route, GatewayTests.Request(route, Model, false).ToJsonString(), ("X-OpenRouter-Key", "fixture")))
            await GatewayTests.Success(response);
        Assert.Empty(writer.Rows);
    }

    [Fact]
    public async Task FailedTelemetryWriteDoesNotChangeResponse()
    {
        const string route = "/v1/responses";
        var request = GatewayTests.Request(route, Model, false).ToJsonString();
        var writer = new TestWriter(fail: true);
        await using var enabled = await Start(writer, () => FixtureHost.Json(Result));
        await using var disabled = await Start(null, () => FixtureHost.Json(Result));
        using var withTelemetry = await enabled.PostAsync(route, request, ("X-OpenRouter-Key", "fixture"));
        using var withoutTelemetry = await disabled.PostAsync(route, request, ("X-OpenRouter-Key", "fixture"));
        Assert.Equal(await GatewayTests.Success(withoutTelemetry), await GatewayTests.Success(withTelemetry));
        await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("luxia", "/v1/chat/completions", "luxia3-llm-8b-0731", "prompt_tokens", 8)]
    [InlineData("luxia", "/api/embeddings", "luxia-embedding", "prompt_tokens", 9)]
    [InlineData("alphaedge", "/api/transcriptions", "alphaaudio-v1", "audio_duration_seconds", 45)]
    [InlineData("alphaedge", "/v1/chat/completions", "alphadigit-fast", "pages", 1)]
    [InlineData("namu", "/api/chat", "translation", "metered_seconds", 2)]
    [InlineData("namu", "/api/transcriptions", "speech-recognition", "audio_seconds", 4)]
    [InlineData("namu", "/v1/audio/speech", "speech-synthesis", "audio_seconds", 3)]
    public async Task LuxiaAlphaEdgeNamu_usage_is_request_scoped(string provider, string route, string model, string counter, int expected)
    {
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/luxia/v1/chat" => FixtureHost.Json("""{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}"""),
            "/luxia/v1/embedding" => FixtureHost.Json("""{"data":[{"index":0,"embedding":[1]}],"usage":{"prompt_tokens":9,"total_tokens":9}}"""),
            "/models/alpha-audio-v1/transcript" => FixtureHost.Json("""{"text":"oui","inference_seconds":2,"audio_duration_seconds":45}"""),
            "/models/alpha-digit-fast/ocr" => FixtureHost.Json("""{"text":"oui","inference_seconds":2}"""),
            "/v1/translate" => FixtureHost.Json("""{"text":"bonjour","characters":30}"""),
            "/v1/transcribe" => FixtureHost.Json("""{"text":"sannu","audio_seconds":4,"language":"ha"}"""),
            "/v1/speech" => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]), Headers = { { "X-Audio-Seconds", "3" } } },
            _ => throw new InvalidOperationException(request.Path)
        }, services =>
        {
            services.AddLuxia().AddAlphaEdge().AddNamu();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["luxia", "alphaedge", "namu"], configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));
        var payload = JsonNode.Parse(route switch
        {
            "/api/chat" => """{"messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"test"}]}],"providerMetadata":{"namu":{"source":"ha","target":"fr"}}}""",
            "/api/embeddings" => """{"values":["test"]}""",
            "/api/transcriptions" => """{"audio":"YWJj","mediaType":"audio/wav","providerOptions":{"namu":{"language":"ha"}}}""",
            "/v1/audio/speech" => """{"input":"test","voice":"nadia","language":"ha"}""",
            _ when provider == "alphaedge" => """{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,UE5H"}}]}]}""",
            _ => """{"messages":[{"role":"user","content":"test"}]}"""
        })!;
        payload["model"] = $"{provider}/{model}";
        using var response = await host.PostAsync(route, payload.ToJsonString(), ($"x-{provider}-key", "fixture"));
        await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(writer.Rows);
        Assert.Equal(model, row.Model);
        Assert.Equal(expected, row.Usage.GetProperty(counter).GetInt32());
        Assert.Equal(provider != "luxia" ? (decimal?)null : route == "/api/embeddings" ? 0.000000018m : 0.00000066m, row.Cost);
        var sent = Assert.Single(host.Requests);
        if (provider == "namu") Assert.Equal("Bearer fixture", sent.Headers["Authorization"]);
        if (model == "speech-recognition")
        {
            Assert.Contains("name=file;", sent.RawBody);
            Assert.Contains("name=language\r\n\r\nha", sent.RawBody);
        }
    }

    private static Task<FixtureHost> Start(TestWriter? writer, Func<HttpResponseMessage> reply, bool authenticated = true, bool liveProviders = false)
        => FixtureHost.StartAsync(_ => reply(), services =>
        {
            if (writer is null) return;
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, media: true, liveProviders: liveProviders, configureApp: app => app.Use((context, next) =>
        {
            if (authenticated) context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }));

    private static JsonElement ReadLastFrame(string stream) => stream.Split('\n')
        .Where(line => line.StartsWith("data: {")).Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..])).Last();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sference_uses_final_delta_and_Hostin_keeps_voice_tokens_out_of_monetary_cost(bool messages)
    {
        var writer = new TestWriter();
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            "/v1/messages" => FixtureHost.Sse(FixtureHost.MessageStart,
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":42,"cache_read_input_tokens":12,"output_tokens":5}}""",
                FixtureHost.MessageStop),
            "/v1/stt" => FixtureHost.Json("""{"id":"j","status":"done","cost":3070,"duration":184.2,"text":"hello"}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, services =>
        {
            services.AddSference().AddHostinUz();
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", Tenant), new("oid", ObjectId)], "test"));
            return next(context);
        }), additionalHttpClients: ["sference", "hostinuz"]);
        using var response = messages
            ? await host.PostAsync("/v1/messages", GatewayTests.Request("/v1/messages", "sference/org/test", true).ToJsonString(), ("X-Sference-Key", "fixture"))
            : await host.PostAsync("/api/transcriptions", """{"model":"hostinuz/stt","audio":"YWJj","mediaType":"audio/wav"}""", ("X-HostinUz-Key", "fixture"));
        await GatewayTests.Success(response);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(writer.Rows);
        Assert.Null(row.Cost);
        if (messages)
        {
            Assert.Equal(42, row.Usage.GetProperty("input_tokens").GetInt32());
            Assert.Equal(12, row.Usage.GetProperty("cache_read_input_tokens").GetInt32());
            Assert.Equal(5, row.Usage.GetProperty("output_tokens").GetInt32());
        }
        else Assert.Equal(3070, row.Usage.GetProperty("cost").GetInt32());
        Assert.Single(host.Requests);
    }

    private sealed class TestWriter(bool fail = false) : IUsageWriter
    {
        public ConcurrentQueue<UsageRecord> Rows { get; } = new();
        public TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            Rows.Enqueue(record);
            First.TrySetResult(record);
            return fail ? Task.FromException(new IOException("Test write failure")) : Task.CompletedTask;
        }
    }
}
