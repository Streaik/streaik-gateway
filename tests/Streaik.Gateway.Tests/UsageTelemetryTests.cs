using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class UsageTelemetryTests
{
    private const string Tenant = "11111111-1111-4111-8111-111111111111";
    private const string ObjectId = "55555555-5555-4555-8555-555555555555";
    private const string Model = "openrouter/vendor/model";
    private const string Result = """{"id":"resp","model":"vendor/model","status":"completed","object":"response","created_at":1700000000,"output":[],"usage":{"input_tokens":2,"output_tokens":6,"total_tokens":8,"cost":0.125}}""";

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
            {"model":"google/{{model}}","state":"evidence","questions":{"flag":{"type":"boolean","instructions":"Check"} } }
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
