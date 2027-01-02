using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class PrimeIntellectRadianceRoutePlexTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Prime = "primeintellect", Radiance = "radiance", Plex = "routeplex";
    private const string Strategy = "X-RoutePlex-Strategy";
    private const string PrimeModels = """
        {"data":[{"id":"vendor/Model","pricing":{"input_usd_per_mtok":2,"output_usd_per_mtok":4}},
                 {"id":"unpriced","pricing":{"input_usd_per_mtok":0,"output_usd_per_mtok":1}}]}
        """;

    [Fact]
    public async Task Discovery_uses_public_paths_without_credentials_and_preserves_prices_limits_and_aliases()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.pinference.ai", "/api/v1/models") => FixtureHost.Json(PrimeModels),
            ("api.radiance.cloud", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","name":"Fixture","description":"Description","owned_by":"vendor",
                          "context_length":8192,"max_output_length":512}]}
                """),
            ("api.routeplex.com", "/api/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"routeplex-ai"},{"id":"ROUTEPLEX-AI-COST"},
                  {"id":"vendor/Model","display_name":"Route","context_window":16384,"max_output_tokens":1024,
                   "pricing":{"input_per_1k":0.002,"output_per_1k":0.004}},{"id":"vendor/Model"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }, keyless: Radiance);
        using var response = await host.GetAsync("/v1/models", Key(Prime), Key(Plex));
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => (string)item!["id"]!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal(9, catalog.Count);
        Assert.All(catalog.Values, model => Assert.Equal("language", (string?)model!["type"]));
        foreach (var id in new[] { Prime, Plex })
        {
            var price = catalog[$"{id}/vendor/Model"]!["pricing"]!;
            Assert.Equal(0.000002m, (decimal)price["input"]!);
            Assert.Equal(0.000004m, (decimal)price["output"]!);
        }
        Assert.Null(catalog["primeintellect/unpriced"]!["pricing"]);
        var radiance = catalog["radiance/vendor/Model"]!;
        Assert.Equal("Fixture", (string?)radiance["name"]);
        Assert.Equal("Description", (string?)radiance["description"]);
        Assert.Equal("vendor", (string?)radiance["owned_by"]);
        Assert.Equal(8192, (int?)radiance["context_window"]);
        Assert.Equal(512, (int?)radiance["max_tokens"]);
        var route = catalog["routeplex/vendor/Model"]!;
        Assert.Equal("Route", (string?)route["name"]);
        Assert.Equal(16384, (int?)route["context_window"]);
        Assert.Equal(1024, (int?)route["max_tokens"]);
        foreach (var suffix in new[] { "", "-cost", "-speed", "-quality", "-balanced" })
            Assert.NotNull(catalog["routeplex/routeplex-ai" + suffix]!["description"]);
    }

    [Theory]
    [InlineData(Prime, Chat, true)]
    [InlineData(Prime, Responses, false)]
    [InlineData(Prime, Messages, true)]
    [InlineData(Prime, Vercel, true)]
    [InlineData(Radiance, Chat, false)]
    [InlineData(Radiance, Responses, true)]
    [InlineData(Radiance, Messages, false)]
    [InlineData(Radiance, Vercel, true)]
    [InlineData(Plex, Chat, false)]
    [InlineData(Plex, Responses, true)]
    [InlineData(Plex, Messages, false)]
    [InlineData(Plex, Vercel, true)]
    public async Task Native_chat_bridges_preserve_scoped_options_and_response_extensions(string provider, string route, bool stream)
    {
        await using var host = await Start(Reply);
        var request = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var native = JsonNode.Parse("""
            {"trace":{"values":[null,true,{"opaque":2}]},"model":"forged","messages":["forged"],"stream":false,
             "authorization":"forged","headers":{"X-RoutePlex-Strategy":"forged"}}
            """)!;
        if (route is Vercel or Responses)
            request[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = native };
        else request[provider] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(Prime), Key(Radiance), Key(Plex), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(provider switch { Prime => "api.pinference.ai", Radiance => "api.radiance.cloud", _ => "api.routeplex.com" }, sent.Host);
        Assert.Equal(provider == Prime ? "/api" + Chat : Chat, sent.Path);
        Assert.Equal("Bearer " + Key(provider).Value, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(Strategy));
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("vendor/Model", (string?)sent.Body["model"]);
        Assert.True(JsonNode.DeepEquals(native["trace"], sent.Body["trace"]));
        Assert.DoesNotContain("forged", sent.RawBody);
        if (stream && provider == Prime) Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
    }

    [Theory]
    [InlineData("-cost", "cost", false)]
    [InlineData("-speed", "speed", true)]
    [InlineData("-quality", "quality", false)]
    [InlineData("-balanced", "balanced", true)]
    [InlineData("", null, false)]
    public async Task RoutePlex_translates_only_routing_aliases_and_preserves_tool_replay(string suffix, string? strategy, bool stream)
    {
        await using var host = await Start(Reply);
        var request = JsonNode.Parse("""
            {"messages":[{"role":"user","content":[{"type":"text","text":"hi"}]},
               {"role":"assistant","tool_calls":[{"type":"function","id":"call_1","function":{"name":"lookup","arguments":"{}"},"opaque":[null,2]}]},
               {"role":"tool","tool_call_id":"call_1","content":"done"},
               {"role":"user","content":[{"type":"text","text":"more","span":{"marker":7}}]}]}
            """)!;
        request["model"] = "routeplex/routeplex-ai" + suffix;
        request["stream"] = stream;
        using var response = await host.PostAsync(Chat, request.ToJsonString(), Key(Plex));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(strategy, sent.Headers.GetValueOrDefault(Strategy));
        Assert.Equal("routeplex-ai", (string?)sent.Body!["model"]);
        var messages = sent.Body["messages"]!;
        Assert.Equal("hi", (string?)messages[0]!["content"]);
        Assert.Equal(2, (int?)messages[1]!["tool_calls"]![0]!["opaque"]![1]);
        Assert.Equal("call_1", (string?)messages[2]!["tool_call_id"]);
        Assert.Equal(7, (int?)messages[3]!["content"]![0]!["span"]!["marker"]);
    }

    [Fact]
    public async Task PrimeIntellect_prices_complete_turns_and_usage_only_tails_once_from_the_public_catalog()
    {
        await using var host = await Start(UsageReply);
        foreach (var stream in new[] { false, true })
        {
            var request = GatewayTests.Request(Chat, "primeintellect/vendor/Model", stream);
            using var response = await host.PostAsync(Chat, request.ToJsonString(), Key(Prime));
            var wire = await GatewayTests.Success(response);
            var result = !stream ? JsonNode.Parse(wire)! : Assert.Single(wire.Split('\n')
                .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line[6..])!), frame => frame["usage"] is not null);
            Assert.Equal(0.000016m, (decimal)result["metadata"]!["gateway"]!["cost"]!);
            Assert.Equal(2, (int?)result["native"]![1]);
        }
        Assert.Single(host.Requests, r => r.Path == "/api/v1/models");
    }

    [Fact]
    public async Task PrimeIntellect_pricing_outage_does_not_discard_successful_inference()
    {
        await using var host = await Start(request => request.Method == "GET" ? new(HttpStatusCode.ServiceUnavailable) : UsageReply(request));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "primeintellect/vendor/Model", false).ToJsonString(), Key(Prime));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("hello", (string?)body["choices"]![0]!["message"]!["content"]);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(Prime)]
    [InlineData(Radiance)]
    [InlineData(Plex)]
    public async Task Public_listing_does_not_enable_anonymous_inference(string provider)
    {
        await using var host = await Start(Reply, keyless: provider);
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, provider + "/vendor/Model", false).ToJsonString());
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, string? keyless = null)
        => FixtureHost.StartAsync(reply, configure: services => services.AddPrimeIntellect().AddRadiance().AddRoutePlex(),
            configureHost: builder => { if (keyless is not null) builder.Configuration[$"Providers:{keyless}:AllowKeylessModelListing"] = "true"; },
            additionalHttpClients: [Prime, Radiance, Plex]);

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request)
        => FixtureHost.Reply(request.Path == "/api" + Chat ? request with { Path = Chat } : request);

    private static HttpResponseMessage UsageReply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/api/v1/models" => FixtureHost.Json(PrimeModels),
        "/api/v1/chat/completions" when request.Stream => FixtureHost.Sse(
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"revision","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"revision","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6},"native":[null,2]}""", "[DONE]"),
        "/api/v1/chat/completions" => FixtureHost.Json("""
            {"id":"c","object":"chat.completion","created":1,"model":"revision","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6},"native":[null,2]}
            """),
        _ => throw new InvalidOperationException(request.Path)
    };
}
