using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class TogetherServerlessTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Web = "/api/chat";
    private const string Catalog = "/v2/supported-models?product=PRODUCT_SERVERLESS&limit=100";
    private const string Model = "moonshotai/Kimi-K3";
    private const string RoutedModel = "together/" + Model;
    private const string Dedicated = "project/custom-endpoint";
    private const decimal Cost = 0.000046m; // (14 - 4) × $2/M + 4 × $0.50/M + 6 × $4/M
    private static readonly (string, string) Key = ("X-Together-Key", "together-fixture");

    [Theory]
    [InlineData("\"prompt_tokens_details\":{\"cached_tokens\":4}")]
    [InlineData("\"cached_tokens\":4")]
    public async Task Late_usage_drives_the_web_token_count_speed_and_cost(string cacheUsage)
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Catalog => Rates(),
            Chat => Stream(cacheUsage, includeUsage: (bool?)r.Body!["stream_options"]?["include_usage"] == true),
            _ => throw new InvalidOperationException(r.Path)
        }, configure: services => services.AddSingleton<TimeProvider, StepClock>(), compatibleChat: true);

        using var response = await host.PostAsync(Web, GatewayTests.Request(Web, RoutedModel, true).ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Contains(frames, f => (string?)f["type"] == "reasoning-delta" && (string?)f["delta"] == "plan");
        var metadata = Assert.Single(frames, f => (string?)f["type"] == "finish")["messageMetadata"]!;
        Assert.Equal(14, (int?)metadata["usage"]!["promptTokens"]);
        Assert.Equal(6, (int?)metadata["usage"]!["completionTokens"]);
        Assert.Equal(20, (int?)metadata["usage"]!["totalTokens"]);
        var gateway = metadata["providerMetadata"]!["gateway"]!;
        Assert.Equal(2d, (double?)gateway["ttft"]);
        Assert.Equal(1.5d, (double?)gateway["tps"]);
        Assert.Equal(Cost, (decimal?)gateway["cost"]);
        Assert.Equal(Model, (string?)Assert.Single(host.Requests, r => r.Path == Chat).Body!["model"]);
    }

    [Fact]
    public async Task Catalog_is_paginated_enriches_only_matching_serverless_ids_and_is_cached_per_key()
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json($$"""[{"id":"{{Model}}","type":"chat","created_at":1700000000},{"id":"{{Dedicated}}","type":"chat"}]"""),
            Catalog => FixtureHost.Json($$"""
                {"data":[{"name":"{{Dedicated}}","products":["PRODUCT_DEDICATED"],"pricing":{"input":99,"output":99} }],"next_cursor":"opaque +/"}
                """),
            Catalog + "&after=opaque%20%2B%2F" => Rates(r.Headers["Authorization"] == "Bearer second-key" ? 8 : 2),
            _ => throw new InvalidOperationException(r.Path)
        }, compatibleChat: true);

        await Check(Key, 0.000002m);
        await Check(Key, 0.000002m);
        await Check(("X-Together-Key", "second-key"), 0.000008m);
        var lookups = host.Requests.Where(r => r.Path.StartsWith(Catalog, StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, lookups.Length);
        Assert.All(lookups, request => Assert.Equal("api.together.ai", request.Host));
        Assert.Equal(2, lookups.Count(r => r.Headers["Authorization"] == "Bearer together-fixture"));
        Assert.Equal(2, lookups.Count(r => r.Headers["Authorization"] == "Bearer second-key"));

        async Task Check((string, string) key, decimal input)
        {
            using var response = await host.GetAsync("/v1/models", key);
            var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
            var kimi = Assert.Single(models, m => (string?)m?["id"] == RoutedModel)!;
            Assert.Equal("language", (string?)kimi["type"]);
            Assert.Equal(1700000000L, (long?)kimi["created"]);
            var pricing = kimi["pricing"]!;
            Assert.Equal(input, decimal.Parse(pricing["input"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(0.000004m, decimal.Parse(pricing["output"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(0.0000005m, decimal.Parse(pricing["input_cache_read"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
            Assert.Null(Assert.Single(models, m => (string?)m?["id"] == $"together/{Dedicated}")!["pricing"]);
        }
    }

    [Theory]
    [InlineData(RoutedModel, true, true, true)]
    [InlineData(RoutedModel, false, true, false)]
    [InlineData(RoutedModel, true, false, false)]
    [InlineData("together/" + Dedicated, true, true, false)]
    public async Task Native_chat_preserves_usage_even_when_no_serverless_price_can_be_estimated(string model, bool available, bool cachedRate, bool estimated)
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Catalog => available ? Rates(cachedRate: cachedRate) : FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable),
            Chat => FixtureHost.Json($$"""
                {"id":"chat_1","model":"{{Model}}","choices":[{"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":14,"completion_tokens":6,"total_tokens":20,"cached_tokens":4} }
                """),
            _ => throw new InvalidOperationException(r.Path)
        }, compatibleChat: true);
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, model, false).ToJsonString(), Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(model, (string?)result["model"]);
        Assert.Equal(20, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(4, (int?)result["usage"]!["cached_tokens"]);
        Assert.Equal(estimated ? Cost : (decimal?)null, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Null(Assert.Single(host.Requests, r => r.Path == Chat).Body!["stream_options"]);
    }

    [Fact]
    public async Task Native_chat_stream_respects_explicit_usage_opt_out()
    {
        await using var host = await FixtureHost.StartAsync(r =>
        {
            Assert.Equal(Chat, r.Path);
            Assert.False((bool?)r.Body!["stream_options"]?["include_usage"]);
            return Stream("\"cached_tokens\":4", includeUsage: false);
        }, compatibleChat: true);
        var request = GatewayTests.Request(Chat, RoutedModel, true);
        request["stream_options"] = new JsonObject { ["include_usage"] = false };
        using var response = await host.PostAsync(Chat, request.ToJsonString(), Key);
        Assert.All(Frames(await GatewayTests.Success(response)), frame => Assert.Null(frame["usage"]));
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage Rates(int input = 2, bool cachedRate = true)
        => FixtureHost.Json($$"""
            {"data":[{"id":"catalog-record","name":"vendor/base-model","serverlessEndpoint":"{{Model}}","products":["PRODUCT_SERVERLESS","PRODUCT_DEDICATED"],
              "pricing":{"input":{{input}},"output":4{{(cachedRate ? ",\"cachedInput\":0.5" : "")}} } }],"next_cursor":null,"object":"list"}
            """);

    private static HttpResponseMessage Stream(string cacheUsage, bool includeUsage)
    {
        List<string> frames = [
            $$"""{"id":"chat_1","model":"{{Model}}","choices":[{"index":0,"delta":{"reasoning_content":"plan"} }]}""",
            $$"""{"id":"chat_1","model":"{{Model}}","choices":[{"index":0,"delta":{"content":"hel"} }]}""",
            $$"""{"id":"chat_1","model":"{{Model}}","choices":[{"index":0,"delta":{"content":"lo"} }]}""",
            $$"""{"id":"chat_1","model":"{{Model}}","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}"""];
        if (includeUsage) frames.Add($$"""
            {"id":"chat_1","choices":[],"usage":{"prompt_tokens":14,"completion_tokens":6,"total_tokens":20,{{cacheUsage}} } }
            """);
        frames.Add("[DONE]");
        return FixtureHost.Sse([.. frames]);
    }

    private static JsonNode[] Frames(string sse) => sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();

    private sealed class StepClock : TimeProvider
    {
        private long tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref tick, 2 * TimeSpan.TicksPerSecond);
    }
}
