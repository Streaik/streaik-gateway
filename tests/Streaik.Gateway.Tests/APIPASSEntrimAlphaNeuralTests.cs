using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class APIPASSEntrimAlphaNeuralTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string Images = "/v1/images/generations";
    private const string Native = """{"steps":[{"score":0.5,"labels":["native",null]}],"ready":true}""";

    [Fact]
    public async Task CatalogDiscoversModelsOnlyForConfiguredProvidersAndKeepsLimitsAndRates()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            return request.Host switch
            {
                "api.apipass.dev" => Authed(request, "apipass", FixtureHost.Json("""
                    {"models":[{"id":"vendor/Chat","display_name":"Vendor Chat","description":"Native catalog","context_length":1000}]}
                    """)),
                "api.entrim.ai" => Authed(request, "entrim", FixtureHost.Json("""
                    {"data":[{"id":"vendor/Chat","name":"Entrim Chat","context_length":32000,"max_output_length":4096,
                    "pricing":{"prompt":"0.000002","completion":0.000004,"input_cache_read":"0.0000005"}}]}
                    """)),
                "proxy.alfnrl.io" => Authed(request, "alphaneural", FixtureHost.Json("""
                    {"data":[{"id":"vendor/vision","capabilities":{"image":true}},{"id":"vendor/dall-e-3"},{"id":"text-embedding-3-small"}]}
                    """)),
                _ => throw new InvalidOperationException(request.Host)
            };
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("apipass"), Key("entrim"), Key("alphaneural"));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        var apipass = models["apipass/vendor/Chat"]!;
        Assert.Equal("Vendor Chat", (string?)apipass["name"]);
        Assert.Equal("Native catalog", (string?)apipass["description"]);
        Assert.Equal(1000, (int?)apipass["context_window"]);
        var entrim = models["entrim/vendor/Chat"]!;
        Assert.Equal("Entrim Chat", (string?)entrim["name"]);
        Assert.Equal(32000, (int?)entrim["context_window"]);
        Assert.Equal(4096, (int?)entrim["max_tokens"]);
        Assert.Equal(0.000002m, (decimal?)entrim["pricing"]?["input"]);
        Assert.Equal(0.000004m, (decimal?)entrim["pricing"]?["output"]);
        Assert.Equal(0.0000005m, (decimal?)entrim["pricing"]?["input_cache_read"]);
        Assert.Equal("image", (string?)models["alphaneural/vendor/vision"]!["type"]);
        Assert.Equal("image", (string?)models["alphaneural/vendor/dall-e-3"]!["type"]);
        Assert.Equal("embedding", (string?)models["alphaneural/text-embedding-3-small"]!["type"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task APIPASSKeepsNativeWireProtocolsAndExtensions(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.apipass.dev", request.Host);
            Assert.Equal(route, request.Path);
            return Authed(request, "apipass", FixtureHost.Reply(request));
        });
        var input = GatewayTests.Request(route, "apipass/vendor/chat", stream);
        input["apipass"] = Options();
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("apipass"), GatewayTests.AnthropicVersion);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains(route == Messages && stream ? "\"future_content\":4" : "\"future_response\":true", body);
        var upstream = Assert.Single(host.Requests);
        AssertNativeOptions(upstream);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal(stream, (bool?)upstream.Body!["stream"]);
        if (route == Messages) Assert.Equal(GatewayTests.AnthropicVersion.Item2, upstream.Headers["anthropic-version"]);
        if (route == Responses) Assert.Equal("hello", (string?)upstream.Body["input"]);
        else Assert.Equal("hello", (string?)upstream.Body["messages"]![0]!["content"]);
    }

    [Theory]
    [InlineData("apipass", Vercel, true)]
    [InlineData("entrim", Chat, false)]
    [InlineData("entrim", Chat, true)]
    [InlineData("entrim", Responses, false)]
    [InlineData("entrim", Responses, true)]
    [InlineData("entrim", Messages, false)]
    [InlineData("entrim", Messages, true)]
    [InlineData("entrim", Vercel, true)]
    [InlineData("alphaneural", Responses, false)]
    [InlineData("alphaneural", Messages, true)]
    [InlineData("alphaneural", Vercel, true)]
    public async Task ChatBackedRoutesTranslateDirectlyAndPreserveNestedProviderJson(string provider, string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            return Authed(request, provider, stream ? FixtureHost.Sse($$"""
                {"id":"chat_1","created":1,"model":"vendor/chat","choices":[{"index":0,"delta":{"content":"hello","native_delta":{{Native}}},"finish_reason":"stop"}],"trace":{{Native}}}
                """, "[DONE]") : FixtureHost.Json($$"""
                {"id":"chat_1","created":1,"model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":"hello","native_message":{{Native}}},"finish_reason":"stop"}],"trace":{{Native}}}
                """));
        });
        var input = GatewayTests.Request(route, $"{provider}/vendor/chat", stream);
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = Options() };
        else input[provider] = Options();

        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains($"\"trace\":{Native}", body);
        Assert.Contains(stream ? "native_delta" : "native_message", body);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(stream, upstream.Stream);
        AssertNativeOptions(upstream);
        Assert.Contains("hello", upstream.Body!["messages"]!.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlphaNeuralEmbeddingsRetainNativeMetadataAndTypedControls(bool vercel)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("text-embedding-3-small", (string?)request.Body!["model"]);
            Assert.Equal("one", (string?)request.Body["input"]![0]);
            Assert.Equal(2, (int?)request.Body["dimensions"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), request.Body["vendor_setting"]));
            var response = FixtureHost.Json($$"""
                {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2],"detail":{{Native}}}],
                 "usage":{"prompt_tokens":2,"total_tokens":2},"trace":{{Native}}}
                """);
            response.Headers.Add("x-request-id", "alpha-embed");
            return Authed(request, "alphaneural", response);
        });
        var input = vercel ? $$"""
            {"model":"alphaneural/text-embedding-3-small","values":["one"],"dimensions":2,
             "providerOptions":{"alphaneural":{"model":"wrong","input":["bad"],"dimensions":7,"vendor_setting":{{Native}} } } }
            """ : $$"""
            {"model":"alphaneural/text-embedding-3-small","input":["one"],"dimensions":2,
             "alphaneural":{"model":"wrong","input":["bad"],"dimensions":7,"vendor_setting":{{Native}} } }
            """;
        using var response = await host.PostAsync(vercel ? "/api/embeddings" : "/v1/embeddings", input, Key("alphaneural"));
        var body = await Read(response);
        if (vercel)
        {
            Assert.Equal(0.2, (double?)body["embeddings"]![0]![1]);
            var raw = body["response"]!["body"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), raw["trace"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), raw["data"]![0]!["detail"]));
        }
        else
        {
            // The OpenAI response DTO has no extension data. Preserve its fixed shape.
            Assert.Equal("alphaneural/text-embedding-3-small", (string?)body["model"]);
            Assert.Equal(0.2, (double?)body["data"]![0]!["embedding"]![1]);
            Assert.Equal(2, (int?)body["usage"]!["total_tokens"]);
        }
    }

    [Fact]
    public async Task AlphaNeuralImageBatchRetainsUrlsWhileVercelAndBufferedSseDownloadWithoutCredentials()
    {
        const string url = "https://cdn.example.com/alpha.png";
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com")
            {
                Assert.Equal("/alpha.png", request.Path);
                Assert.Null(request.Headers.GetValueOrDefault("Authorization"));
                Assert.Null(request.Headers.GetValueOrDefault("x-alphaneural-key"));
                var content = new ByteArrayContent([4, 5, 6]);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return new(HttpStatusCode.OK) { Content = content };
            }
            Assert.Equal(Images, request.Path);
            Assert.Equal("proxy.alfnrl.io", request.Host);
            Assert.Equal("vendor/dall-e-3", (string?)request.Body!["model"]);
            Assert.Equal("draw an owl", (string?)request.Body["prompt"]);
            Assert.Equal(2, (int?)request.Body["n"]);
            Assert.Equal("url", (string?)request.Body["response_format"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), request.Body["vendor_setting"]));
            Assert.False(request.Stream);
            Assert.False((bool?)request.Body["stream"]);
            Assert.Null(request.Body["files"]);
            Assert.Null(request.Body["seed"]);
            return Authed(request, "alphaneural", FixtureHost.Json($$"""
                {"created":1,"data":[{"b64_json":"AQID","detail":{{Native}}},{"url":"{{url}}"}],"trace":{{Native}}}
                """));
        });
        var batch = JsonNode.Parse($$"""
            {"model":"alphaneural/vendor/dall-e-3","prompt":"draw an owl","n":2,"response_format":"url",
             "alphaneural":{"model":"wrong","prompt":"wrong","n":99,"stream":true,"vendor_setting":{{Native}} } }
            """)!.AsObject();
        using var native = await host.PostAsync(Images, batch.ToJsonString(), Key("alphaneural"));
        var result = await Read(native);
        Assert.Equal(url, (string?)result["data"]![1]!["url"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), result["providerMetadata"]!["alphaneural"]!["data"]![0]!["detail"]));
        Assert.Single(host.Requests);

        batch["stream"] = true;
        using var stream = await host.PostAsync(Images, batch.ToJsonString(), Key("alphaneural"));
        var completed = (await GatewayTests.Success(stream)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        Assert.Equal(new[] { "AQID", "BAUG" }, completed.Select(item => (string?)item["b64_json"]));
        Assert.All(completed, item =>
        {
            Assert.Equal("image_generation.completed", (string?)item["type"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), item["providerMetadata"]!["alphaneural"]!["trace"]));
        });

        using var vercel = await host.PostAsync("/api/images", $$"""
            {"model":"alphaneural/vendor/dall-e-3","prompt":"draw an owl","n":2,"seed":9,"aspectRatio":"1:1",
             "files":[{"type":"file","data":"AQID","mediaType":"image/png"}],
             "providerOptions":{"alphaneural":{"responseFormat":"url","vendor_setting":{{Native}} } } }
            """, Key("alphaneural"));
        var image = await Read(vercel);
        Assert.Equal("data:image/png;base64,BAUG", (string?)image["images"]![1]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), image["providerMetadata"]!["alphaneural"]!["trace"]));
        Assert.Equal(new[] { "files", "seed", "aspectRatio" }, image["warnings"]!.AsArray().Select(item => (string?)item!["feature"]));
        Assert.Equal(2, host.Requests.Count(request => request.Host == "cdn.example.com"));
    }

    [Fact]
    public async Task AlphaNeuralGptImageRoutingUsesGenerationAndRejectsEdits()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Images, request.Path);
            Assert.Equal("vendor/gpt-image-1", (string?)request.Body!["model"]);
            Assert.Null(request.Body["response_format"]);
            return Authed(request, "alphaneural", FixtureHost.Json("""{"created":1,"data":[{"base64":"AQID"}]}"""));
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"alphaneural/vendor/gpt-image-1","input":"draw an owl"}
            """, Key("alphaneural"));
        var result = await Read(response);
        Assert.Equal("image_generation_call", (string?)result["output"]![0]!["type"]);
        Assert.Equal("AQID", (string?)result["output"]![0]!["result"]);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"alphaneural/vendor/gpt-image-1","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Key("alphaneural"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, apiPassEntrimAlphaNeural: true);

    private static JsonNode Options() => JsonNode.Parse($$"""
        {"vendor_setting":{{Native}},"model":"wrong","input":"wrong","messages":[],"headers":{"Authorization":"wrong"} }
        """)!;

    private static void AssertNativeOptions(FixtureHost.UpstreamRequest upstream)
    {
        Assert.Equal("vendor/chat", (string?)upstream.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream.Body["vendor_setting"]));
        Assert.Null(upstream.Body["headers"]);
    }

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"fixture-{provider}");

    private static HttpResponseMessage Authed(FixtureHost.UpstreamRequest request, string provider, HttpResponseMessage response)
    {
        Assert.Equal($"Bearer {Key(provider).Item2}", request.Headers.GetValueOrDefault("Authorization"));
        return response;
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
