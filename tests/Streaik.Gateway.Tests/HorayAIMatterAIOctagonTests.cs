using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.HorayAI;
using Streaik.Providers.MatterAI;
using Streaik.Providers.Octagon;

namespace Streaik.Gateway.Tests;

public sealed class HorayAIMatterAIOctagonTests
{
    private const string Chat = "/v1/chat/completions", MatterChat = "/v1/web/chat/completions", Responses = "/v1/responses",
        Messages = "/v1/messages", Vercel = "/api/chat", Images = "/v1/images/generations";
    private const string Horay = "horayai", Matter = "matterai", Octagon = "octagon";
    private const string Flux = "black-forest-labs/FLUX.1-schnell";
    private const string Native = """{"nested":[null,false,0,{"empty":[]}]}""";
    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"{provider}-fixture");

    [Fact]
    public async Task Models_preserve_nested_ids_limits_prices_and_image_routing()
    {
        await using var host = await Start(Reply);
        using var response = await host.GetAsync("/v1/models", Key(Horay), Key(Matter), Key(Octagon));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(node => (string)node!["id"]!);
        Assert.Equal(2048, (int)models[$"{Horay}/vendor/text"]!["max_tokens"]!);
        Assert.Equal(8192, (int)models[$"{Horay}/vendor/text"]!["context_window"]!);
        Assert.Equal("image", (string?)models[$"{Horay}/{Flux}"]!["type"]);
        Assert.Equal("Matter model", (string?)models[$"{Matter}/vendor/text"]!["name"]);
        Assert.Equal(4096, (int)models[$"{Matter}/vendor/text"]!["max_tokens"]!);
        Assert.Equal(0.000002m, (decimal)models[$"{Matter}/vendor/text"]!["pricing"]!["input"]!);
        Assert.Equal(0.000005m, (decimal)models[$"{Matter}/vendor/text"]!["pricing"]!["output"]!);
        Assert.Contains($"{Octagon}/octagon-agent", models.Keys);
        Assert.Contains($"{Octagon}/octagon-prediction-markets-agent", models.Keys);
        Assert.Contains($"{Octagon}/octagon-deep-research-agent", models.Keys);

        Assert.Equal("Bearer horayai-fixture", Assert.Single(host.Requests, r => r.Host == "api.horay.ai").Headers["Authorization"]);
        var publicCatalog = Assert.Single(host.Requests, r => r.Host == "api.matterai.so");
        Assert.Equal("/v1/models", publicCatalog.Path);
        Assert.False(publicCatalog.Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.octagonagents.com");
    }

    [Theory]
    [InlineData(Horay, Chat, Chat, false)]
    [InlineData(Horay, Chat, Chat, true)]
    [InlineData(Horay, Responses, Chat, false)]
    [InlineData(Horay, Messages, Chat, true)]
    [InlineData(Horay, Vercel, Chat, true)]
    [InlineData(Matter, Chat, MatterChat, false)]
    [InlineData(Matter, Chat, MatterChat, true)]
    [InlineData(Matter, Responses, Responses, false)]
    [InlineData(Matter, Responses, Responses, true)]
    [InlineData(Matter, Messages, Messages, false)]
    [InlineData(Matter, Messages, Messages, true)]
    [InlineData(Matter, Vercel, MatterChat, true)]
    [InlineData(Octagon, Chat, Chat, false)]
    [InlineData(Octagon, Chat, Chat, true)]
    [InlineData(Octagon, Responses, Responses, false)]
    [InlineData(Octagon, Responses, Responses, true)]
    [InlineData(Octagon, Messages, Responses, false)]
    [InlineData(Octagon, Messages, Responses, true)]
    [InlineData(Octagon, Vercel, Responses, true)]
    public async Task Text_routes_preserve_the_upstream_dialect_and_raw_options(string provider, string route, string path, bool stream)
    {
        await using var host = await Start(Reply);
        var model = provider == Octagon ? "octagon-agent" : "vendor/text";
        var input = Request(route, $"{provider}/{model}", stream);
        var options = new JsonObject { ["native"] = JsonNode.Parse(Native), ["model"] = "ignored", ["stream"] = !stream,
            ["authorization"] = "ignored" };
        input[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = options };
        using var response = route == Messages && provider == Matter
            ? await host.PostAsync(route, input.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"))
            : await host.PostAsync(route, input.ToJsonString(), Key(provider));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        if (path != Messages || !stream) Assert.Contains("future_response", result);
        else Assert.Contains("future_content", result);

        var call = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(provider switch { Horay => "api.horay.ai", Matter => "api2.matterai.so", _ => "api.octagonagents.com" }, call.Host);
        Assert.Equal(path, call.Path);
        Assert.Equal(stream, call.Stream);
        Assert.Equal($"Bearer {provider}-fixture", call.Headers["Authorization"]);
        Assert.Equal(model, (string?)call.Body!["model"]);
        Assert.Equal(stream, (bool?)call.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["native"]));
        Assert.Null(call.Body["authorization"]);
        Assert.Null(call.Body["providerOptions"]);
        Assert.Null(call.Body["providerMetadata"]);
        if (path == Messages)
        {
            Assert.Equal("2023-06-01", call.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", call.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Horay_image_generation_returns_inline_media_and_safe_native_metadata(bool stream)
    {
        await using var host = await Start(Reply);
        var input = $$$$"""
            {"model":"{{{{Horay}}}}/{{{{Flux}}}}","prompt":"A forest","size":"768x512","n":2,"stream":{{{{(stream ? "true" : "false")}}}},
             "providerOptions":{"horayai":{"seed":0,"native":{{{{Native}}}},"model":"ignored","stream":true}}}
            """;
        using var response = await host.PostAsync(Images, input, Key(Horay));
        var result = await GatewayTests.Success(response);
        Assert.Contains("AQID", result);
        Assert.Contains("webp", result);
        Assert.Contains("request_id", result);
        Assert.Contains("providerMetadata", result);
        Assert.DoesNotContain("cdn-signature", result);
        if (stream) Assert.Contains("image_generation.completed", result);
        else Assert.Equal("n", (string?)JsonNode.Parse(result)!["warnings"]![0]!["feature"]);

        var generated = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("/v1/image/generations", generated.Path);
        Assert.Equal("Bearer horayai-fixture", generated.Headers["Authorization"]);
        Assert.Equal(Flux, (string?)generated.Body!["model"]);
        Assert.Equal("768x512", (string?)generated.Body["image_size"]);
        Assert.Equal(0, (int)generated.Body["seed"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), generated.Body["native"]));
        Assert.Null(generated.Body["n"]);
        Assert.Null(generated.Body["stream"]);
        var download = Assert.Single(host.Requests, r => r.Host == "assets.example.test");
        Assert.Equal("/output.webp?sig=cdn-signature", download.Path);
        Assert.False(download.Headers.ContainsKey("Authorization"));
        Assert.False(download.Headers.ContainsKey("x-horayai-key"));
    }

    [Fact]
    public async Task Horay_honors_explicit_url_delivery_without_fetching_the_asset()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(Images, $$$"""
            {"model":"{{{Horay}}}/{{{Flux}}}","prompt":"A forest","response_format":"url","horayai":{"image_size":"native-preset"}}
            """, Key(Horay));
        var result = await Body(response);
        Assert.Equal("https://assets.example.test/output.webp?sig=cdn-signature", (string?)result["data"]![0]!["url"]);
        Assert.Null(result["data"]![0]!["b64_json"]);
        Assert.Equal("native-preset", (string?)Assert.Single(host.Requests).Body!["image_size"]);
    }

    private static JsonObject Request(string route, string model, bool stream)
    {
        var input = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (route == Responses) input["input"] = "hello";
        else if (route == Vercel) input["messages"] = JsonNode.Parse("""[{"id":"user","role":"user","parts":[{"type":"text","text":"hello"}]}]""");
        else input["messages"] = JsonNode.Parse("""[{"role":"user","content":"hello"}]""");
        if (route == Messages) input["max_tokens"] = 32;
        return input;
    }

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.horay.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/text","context_length":8192,"max_output_tokens":2048}]}"""),
        ("api.matterai.so", "/v1/models") => FixtureHost.Json("""
            {"data":[{"id":"vendor/text","name":"Matter model","context_length":16384,"max_output_length":4096,
                      "pricing":{"prompt":"0.000002","completion":0.000005}}]}
            """),
        ("api.horay.ai", "/v1/image/generations") => FixtureHost.Json("""
            {"images":[{"url":"https://assets.example.test/output.webp?sig=cdn-signature","seed":0}],"request_id":"gen-1"}
            """),
        ("assets.example.test", "/output.webp?sig=cdn-signature") => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/webp") } }
        },
        ("api2.matterai.so", MatterChat) => FixtureHost.Reply(request with { Path = Chat }),
        (_, Chat or Responses or Messages) => FixtureHost.Reply(request),
        _ => throw new InvalidOperationException($"Unexpected fixture request: {request.Host}{request.Path}")
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddHorayAI().AddMatterAI().AddOctagon(),
            additionalHttpClients: [Horay, "horayai-assets", Matter, "matterai-catalog", Octagon]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
