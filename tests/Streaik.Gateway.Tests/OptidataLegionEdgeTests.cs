using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class OptidataLegionEdgeTests
{
    private const string OptidataHost = "inference.evoke.opd.run";
    private const string LegionEdgeHost = "inference.legionedge.ai";
    private static readonly (string, string) OptidataKey = ("X-Optidata-Key", "optidata-fixture");
    private static readonly (string, string) LegionEdgeKey = ("X-LegionEdge-Key", "legionedge-fixture");

    [Fact]
    public async Task Discovery_uses_each_inference_key_and_merges_only_known_rates()
    {
        await using var host = await Start(request => request.Host switch
        {
            OptidataHost => FixtureHost.Json("""
                {"data":[{"id":"vendor/Shared","type":"chat","context_length":131072},
                         {"id":"vendor/Shared","type":"embedding","context_length":4096}]}
                """),
            LegionEdgeHost => FixtureHost.Json("""
                {"data":[{"id":"deepseek-v4-flash"},{"id":"vendor/Private-Model"}]}
                """),
            _ => throw new InvalidOperationException($"Unexpected upstream: {request.Host}")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", OptidataKey, LegionEdgeKey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var shared = models.Where(row => (string?)row?["id"] == "optidata/vendor/Shared").ToArray();
        Assert.Equal(2, shared.Length);
        Assert.Equal(131072, (int?)Assert.Single(shared, row => (string?)row?["type"] == "language")!["context_window"]);
        Assert.Equal(4096, (int?)Assert.Single(shared, row => (string?)row?["type"] == "embedding")!["context_window"]);
        Assert.All(shared, row => Assert.Null(row!["pricing"]));

        var listed = Assert.Single(models, row => (string?)row?["id"] == "legionedge/deepseek-v4-flash")!;
        Assert.Equal("language", (string?)listed["type"]);
        var price = listed["pricing"]!;
        Assert.Equal(0.00000030m, price["input"]!.GetValue<decimal>());
        Assert.Equal(0.00000120m, price["output"]!.GetValue<decimal>());
        Assert.Null(price["input_cache_read"]);
        Assert.Null(Assert.Single(models, row => (string?)row?["id"] == "legionedge/vendor/Private-Model")!["pricing"]);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal(("GET", "/v1/models"), (request.Method, request.Path)));
    }

    [Theory]
    [InlineData("optidata", "/v1/chat/completions", false)]
    [InlineData("optidata", "/v1/chat/completions", true)]
    [InlineData("legionedge", "/v1/chat/completions", false)]
    [InlineData("legionedge", "/v1/chat/completions", true)]
    [InlineData("legionedge", "/api/chat", true)]
    [InlineData("legionedge", "/v1/responses", false)]
    [InlineData("legionedge", "/v1/messages", false)]
    public async Task Chat_and_compatibility_routes_capture_usage_without_billing_requests(string provider, string route, bool stream)
    {
        var optidata = provider == "optidata";
        var model = optidata ? "vendor/Chat" : "deepseek-v4-flash";
        const string usage = """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}""";
        var writer = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal((optidata ? OptidataHost : LegionEdgeHost, "/v1/chat/completions", "POST"), (request.Host, request.Path, request.Method));
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(stream, request.Stream);
            if (route == "/v1/chat/completions")
                Assert.Equal(192, (int?)request.Body["max_completion_tokens"]);
            return stream ? FixtureHost.Sse($$"""
                {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}
                """, $$"""{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[],"usage":{{usage}} }""", "[DONE]")
                : FixtureHost.Json($$"""
                {"id":"chat_1","object":"chat.completion","created":1,"model":"{{model}}","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{{usage}} }
                """);
        }, writer);
        var payload = GatewayTests.Request(route, $"{provider}/{model}", stream);
        if (route == "/v1/chat/completions") payload["max_completion_tokens"] = 192;
        using var response = await host.PostAsync(route, payload.ToJsonString(), optidata ? OptidataKey : LegionEdgeKey);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var row = await writer.Record.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((provider, model, route), (row.Provider, row.Model, row.Endpoint));
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(3L, row.OutputTokens);
        Assert.Equal(optidata ? (decimal?)null : 0.000006m, row.Cost);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/api/chat", true)]
    public async Task Optidata_uses_native_stateless_responses_and_captures_final_usage(string route, bool stream)
    {
        const string result = """
            {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"vendor/Chat","output":[],"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11,"input_tokens_details":{"cached_tokens":2}}}
            """;
        var writer = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal((OptidataHost, "/v1/responses"), (request.Host, request.Path));
            var input = request.Body!;
            Assert.Equal("vendor/Chat", (string?)input["model"]);
            Assert.False((bool?)input["store"]);
            Assert.Equal(stream, (bool?)input["stream"]);
            if (route == "/api/chat") return FixtureHost.Reply(request);
            Assert.Equal("Hello", (string?)input["input"]);
            Assert.Equal("Be concise.", (string?)input["instructions"]);
            Assert.Equal(256, (int?)input["max_output_tokens"]);
            Assert.Equal("medium", (string?)input["reasoning"]?["effort"]);
            Assert.Equal("lookup", (string?)Assert.Single(input["tools"]!.AsArray())!["name"]);
            return stream ? FixtureHost.Sse(
                """{"type":"response.reasoning_text.delta","sequence_number":1,"output_index":0,"item_id":"rs_1","content_index":0,"delta":"thinking"}""",
                $$"""{"type":"response.completed","sequence_number":2,"response":{{result}} }""") : FixtureHost.Json(result);
        }, writer);
        var payload = route == "/api/chat" ? GatewayTests.Request(route, "optidata/vendor/Chat", true) : JsonNode.Parse("""
            {"model":"optidata/vendor/Chat","input":"Hello","instructions":"Be concise.","store":false,"max_output_tokens":256,
             "reasoning":{"effort":"medium"},"tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}]}
            """)!;
        if (route == "/v1/responses") payload["stream"] = stream;
        using var response = await host.PostAsync(route, payload.ToJsonString(), OptidataKey);
        var body = await GatewayTests.Success(response);
        if (route == "/api/chat") Assert.Contains("hello", body);
        else
        {
            Assert.Contains("cached_tokens", body);
            if (stream) Assert.Contains("response.reasoning_text.delta", body);
        }
        var row = await writer.Record.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(8L, row.InputTokens);
        Assert.Equal(3L, row.OutputTokens);
        Assert.Null(row.Cost);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/embeddings", "input")]
    [InlineData("/api/embeddings", "values")]
    public async Task Optidata_forwards_embedding_options_and_captures_usage(string route, string input)
    {
        var writer = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal((OptidataHost, "/v1/embeddings"), (request.Host, request.Path));
            Assert.Equal("vendor/Vector", (string?)request.Body!["model"]);
            Assert.Equal("Hello", (string?)Assert.Single(request.Body["input"]!.AsArray()));
            Assert.Equal(2, (int?)request.Body["dimensions"]);
            Assert.Equal("float", (string?)request.Body["encoding_format"]);
            return FixtureHost.Json("""
                {"model":"vendor/Vector","object":"list","data":[{"object":"embedding","index":0,"embedding":[0.25,0.75]}],
                 "usage":{"prompt_tokens":5,"total_tokens":5}}
                """);
        }, writer);
        using var response = await host.PostAsync(route, $$"""
            {"model":"optidata/vendor/Vector","{{input}}":["Hello"],"dimensions":2,"encoding_format":"float"}
            """, OptidataKey);
        Assert.Contains("0.25", await GatewayTests.Success(response));
        var row = await writer.Record.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5L, row.InputTokens);
        Assert.Null(row.Cost);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task LegionEdge_does_not_send_embedding_requests_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        using var response = await host.PostAsync("/v1/embeddings", """{"model":"legionedge/example","input":"Hello"}""", LegionEdgeKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, UsageProbe? writer = null)
        => FixtureHost.StartAsync(request =>
        {
            var key = request.Host switch
            {
                OptidataHost => OptidataKey.Item2,
                LegionEdgeHost => LegionEdgeKey.Item2,
                _ => throw new InvalidOperationException($"Unexpected upstream: {request.Host}")
            };
            Assert.Equal($"Bearer {key}", request.Headers["Authorization"]);
            return upstream(request);
        }, services =>
        {
            services.AddOptidata().AddLegionEdge();
            if (writer is null) return;
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([new("tid", "11111111-1111-4111-8111-111111111111"),
                new("oid", "55555555-5555-4555-8555-555555555555")], "test"));
            return next(context);
        }), additionalHttpClients: ["optidata", "legionedge"]);

    private sealed class UsageProbe : IUsageWriter
    {
        public TaskCompletionSource<UsageRecord> Record { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            Record.TrySetResult(record);
            return Task.CompletedTask;
        }
    }
}
