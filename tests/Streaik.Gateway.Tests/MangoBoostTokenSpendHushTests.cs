using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class MangoBoostTokenSpendHushTests
{
    private const string MangoBoost = "mangoboost", TokenSpend = "tokenspend", Hush = "hush";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat", Models = "/v1/models";
    private const string NativeModel = "vendor/Model";
    private const string Future = """{"values":[null,false,{"revision":3}]}""";

    [Fact]
    public async Task Model_listing_preserves_native_ids_and_Hush_limits_and_price_units()
    {
        await using var host = await Start(request => FixtureHost.Json(request.Host == Host(Hush) ? """
            {"data":[{"id":"vendor/Model","display_name":"Vendor Model","owned_by":"vendor",
                "context_window":131072,"max_output_tokens":16384,"pricing":{"input":"500000","output":"2750000"}},
                {"id":"retired","active":false},{"id":" "}]}
            """ : """
            {"data":[{"id":"vendor/Model","owned_by":"vendor","created":1700000000}]}
            """));

        using var anonymous = await host.GetAsync(Models);
        Assert.Empty((await ReadModelList(anonymous)).Data);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync(Models, Key(MangoBoost), Key(TokenSpend), Key(Hush));
        var models = (await ReadModelList(response)).Data.ToDictionary(model => model.Id);
        Assert.Equal(3, models.Count);
        var hush = models[$"{Hush}/{NativeModel}"];
        Assert.Equal("Vendor Model", hush.Name);
        Assert.Equal("language", hush.Type);
        Assert.Equal(131072, hush.ContextWindow);
        Assert.Equal(16384, hush.MaxTokens);
        Assert.NotNull(hush.Pricing);
        Assert.Equal(0.0000005m, hush.Pricing.Input);
        Assert.Equal(0.00000275m, hush.Pricing.Output);
        Assert.Equal(1700000000L, models[$"{MangoBoost}/{NativeModel}"].Created);
        Assert.Equal("vendor", models[$"{TokenSpend}/{NativeModel}"].OwnedBy);
        Assert.Equal(3, host.Requests.Count);
        foreach (var provider in new[] { MangoBoost, TokenSpend, Hush })
        {
            var sent = Assert.Single(host.Requests, request => request.Host == Host(provider));
            Assert.Equal("GET", sent.Method);
            Assert.Equal(Models, sent.Path);
            Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        }
    }

    [Theory]
    [InlineData(MangoBoost, Chat, Chat, false)]
    [InlineData(MangoBoost, Chat, Chat, true)]
    [InlineData(MangoBoost, Messages, Messages, false)]
    [InlineData(MangoBoost, Messages, Messages, true)]
    [InlineData(MangoBoost, Responses, Chat, false)]
    [InlineData(MangoBoost, Responses, Chat, true)]
    [InlineData(MangoBoost, Web, Chat, true)]
    [InlineData(TokenSpend, Chat, Chat, false)]
    [InlineData(TokenSpend, Chat, Chat, true)]
    [InlineData(TokenSpend, Messages, Messages, false)]
    [InlineData(TokenSpend, Messages, Messages, true)]
    [InlineData(TokenSpend, Responses, Responses, false)]
    [InlineData(TokenSpend, Responses, Responses, true)]
    [InlineData(TokenSpend, Web, Responses, true)]
    [InlineData(Hush, Chat, Chat, false)]
    [InlineData(Hush, Chat, Chat, true)]
    [InlineData(Hush, Messages, Chat, false)]
    [InlineData(Hush, Messages, Chat, true)]
    [InlineData(Hush, Responses, Responses, false)]
    [InlineData(Hush, Responses, Responses, true)]
    [InlineData(Hush, Web, Chat, true)]
    public async Task Routes_preserve_native_metadata_and_use_the_correct_endpoint_and_auth(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var model = $"{provider}/{NativeModel}";
        var body = GatewayTests.Request(route, model, stream);
        var options = JsonNode.Parse($$"""
            {"future_option":{{Future}},"model":"different-model","stream":{{(stream ? "false" : "true")}},
             "authorization":"bad-key","x-api-key":"bad-key","headers":{"Authorization":"bad-key"},"messages":[],"input":"bad-input"}
            """)!;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = options };
        else if (route == upstream) body["providerOptions"] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["ignore_me"] = true } };
        else body[provider] = options;

        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("bad-key", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(Host(provider), sent.Host);
        Assert.Equal(NativeModel, (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["future_option"]));
        Assert.DoesNotContain("bad-input", sent.Body.ToJsonString());
        if (upstream != Responses) Assert.Single(sent.Body["messages"]!.AsArray());
        foreach (var field in new[] { "providerOptions", "providerMetadata", provider, "ignore_me", "authorization", "x-api-key", "headers" })
            Assert.False(sent.Body.AsObject().ContainsKey(field), $"Unexpected outbound field: {field}");

        if (upstream == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
        if (provider == MangoBoost && upstream == Messages)
        {
            Assert.Equal("fixture-mangoboost", sent.Headers["x-api-key"]);
            Assert.False(sent.Headers.ContainsKey("Authorization"));
        }
        else
        {
            Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
            Assert.False(sent.Headers.ContainsKey("x-api-key"));
        }

        Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);
        if (route == Web)
        {
            var finish = GatewayTests.Part(wire, "finish")["messageMetadata"]!;
            Assert.Equal(model, (string?)finish["model"]);
            Assert.NotNull(finish["providerMetadata"]?[provider]);
        }
        if (stream)
        {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(route switch { Messages => "message_stop", Responses => "response.completed", _ => "[DONE]" }, wire);
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddMangoBoost().AddTokenSpend().AddHush(),
            additionalHttpClients: [MangoBoost, TokenSpend, Hush]);

    private static async Task<ModelResponse> ReadModelList(HttpResponseMessage response)
        => JsonSerializer.Deserialize<ModelResponse>(await GatewayTests.Success(response))!;

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    private static string Host(string provider) => provider switch
    {
        MangoBoost => "api.mangoboost.io",
        TokenSpend => "api.tokenspend.dev",
        Hush => "www.hushcompute.xyz",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };
}
