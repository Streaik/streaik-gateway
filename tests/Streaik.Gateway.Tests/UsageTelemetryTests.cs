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
        Assert.False(Assert.Single(host.Requests).Headers.Keys.Contains("X-Streaik-Client-Name", StringComparer.OrdinalIgnoreCase));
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
