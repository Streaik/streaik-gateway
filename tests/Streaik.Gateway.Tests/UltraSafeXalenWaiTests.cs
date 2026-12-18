using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class UltraSafeXalenWaiTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Generation = "/v1/images/generations", Edit = "/v1/images/edits";
    private const string WaiModels = """
        {"data":[{"id":"publisher/Model","context_length":65536,"max_output_length":4096,
          "pricing":{"prompt":"0","completion":0.000002,"input_cache_reads":"0.0000005"}},
          {"id":"vendor/Paint","type":"image"},{"id":"mmaudio"},{"id":"provider/video","type":"video"}]}
        """;
    private const string ImageResult = """
        {"created":42,"data":[{"url":"https://assets.wai.test/render.png?ticket=example","native":{"precision":[null,true]}}],
         "trace":{"id":12},"api_key":"test-wai"}
        """;

    [Fact]
    public async Task Discovery_keeps_native_ids_and_only_lists_implemented_modalities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.us.tech" => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","name":"Native Chat"},{"id":"vendor/Image","type":"image"}]}"""),
            "api.xalen.io" => FixtureHost.Json("""{"data":[{"id":"publisher/Vedika","owned_by":"vendor"},{"id":"publisher/Vedika"}]}"""),
            "api.w.ai" => FixtureHost.Json(WaiModels),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", Key("ultrasafe"), Key("xalen"), Key("wai"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("Native Chat", (string?)models["ultrasafe/vendor/Chat"]!["name"]);
        Assert.Equal("language", (string?)models["xalen/publisher/Vedika"]!["type"]);
        Assert.Equal("vendor", (string?)models["xalen/publisher/Vedika"]!["owned_by"]);
        Assert.Equal("image", (string?)models["wai/vendor/Paint"]!["type"]);
        var wai = models["wai/publisher/Model"]!;
        Assert.Equal(65536, (int?)wai["context_window"]);
        Assert.Equal(4096, (int?)wai["max_tokens"]);
        Assert.Equal(0m, (decimal?)wai["pricing"]!["input"]);
        Assert.Equal(0.0000005m, (decimal?)wai["pricing"]!["input_cache_read"]);
        Assert.DoesNotContain("ultrasafe/vendor/Image", models.Keys);
        Assert.DoesNotContain("wai/mmaudio", models.Keys);
        Assert.DoesNotContain("wai/provider/video", models.Keys);
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
        AssertAuth(Assert.Single(host.Requests, r => r.Host == "api.us.tech"), "ultrasafe");
        AssertAuth(Assert.Single(host.Requests, r => r.Host == "api.xalen.io"), "xalen");
        AssertAuth(Assert.Single(host.Requests, r => r.Host == "api.w.ai"), "wai");
    }

    [Theory]
    [InlineData("ultrasafe", Chat, false, Chat)]
    [InlineData("ultrasafe", Chat, true, Chat)]
    [InlineData("ultrasafe", Messages, false, Chat)]
    [InlineData("ultrasafe", Responses, true, Chat)]
    [InlineData("ultrasafe", Web, true, Chat)]
    [InlineData("xalen", Chat, false, Chat)]
    [InlineData("xalen", Chat, true, Chat)]
    [InlineData("xalen", Messages, true, Chat)]
    [InlineData("xalen", Responses, false, Chat)]
    [InlineData("xalen", Web, true, Chat)]
    [InlineData("wai", Chat, false, Chat)]
    [InlineData("wai", Chat, true, Chat)]
    [InlineData("wai", Responses, false, Responses)]
    [InlineData("wai", Responses, true, Responses)]
    [InlineData("wai", Messages, true, Chat)]
    [InlineData("wai", Web, true, Chat)]
    public async Task Text_uses_native_or_bridged_protocols_and_preserves_provider_fields(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start();
        var request = GatewayTests.Request(route, provider + "/publisher/Model", stream);
        var options = JsonNode.Parse("""{"future":{"values":[true,null]},"authorization":"forged","model":"forged","stream":false,"messages":[],"input":"forged"}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        if (upstream == Chat || stream) Assert.Contains("future_response", output);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        AssertAuth(sent, provider);
        Assert.Equal("publisher/Model", (string?)sent.Body!["model"]);
        Assert.Equal("[true,null]", sent.Body["future"]!["values"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        Assert.DoesNotContain("forged", sent.RawBody);
        Assert.Equal(stream, sent.Stream);
    }

    [Fact]
    public async Task Vercel_reasoning_metadata_can_be_replayed_on_a_fresh_gateway()
    {
        await using var first = await Start(_ => FixtureHost.Sse(
            """{"id":"chat_1","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"previous thought"}}]}""",
            """{"id":"chat_1","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""", "[DONE]"));
        var history = GatewayTests.Request(Web, "xalen/publisher/Model", true);
        using var initial = await first.PostAsync(Web, history.ToJsonString(), Key("xalen"));
        var end = GatewayTests.Part(await GatewayTests.Success(initial), "reasoning-end");
        var assistant = JsonNode.Parse("""{"id":"a","role":"assistant","parts":[{"type":"reasoning","text":"previous thought"},{"type":"text","text":"hello"}]}""")!;
        assistant["parts"]![0]!["providerMetadata"] = end["providerMetadata"]!.DeepClone();
        history["messages"]!.AsArray().Add(assistant);
        history["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        await using var fresh = await Start();
        using var followup = await fresh.PostAsync(Web, history.ToJsonString(), Key("xalen"));
        await GatewayTests.Success(followup);
        var previous = Assert.Single(Assert.Single(fresh.Requests).Body!["messages"]!.AsArray(), row => (string?)row!["role"] == "assistant");
        Assert.Equal("previous thought", (string?)previous!["reasoning_content"]);
    }

    [Fact]
    public async Task Wai_discovered_image_model_works_in_web_chat_and_downloads_without_credentials()
    {
        await using var host = await Start(ImageReply);
        using var response = await host.PostAsync(Web, """
            {"model":"wai/vendor/Paint","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"paint"}]}],
             "providerMetadata":{"wai":{"steps":14,"seed":52,"future":{"color":[null,"blue"]}}}}
            """, Key("wai"));
        var output = await GatewayTests.Success(response);
        var file = GatewayTests.Part(output, "file");
        Assert.Equal("data:image/png;base64,AQID", (string?)file["url"]);
        var metadata = GatewayTests.Part(output, "finish")["messageMetadata"]!["providerMetadata"]!["wai"]!;
        Assert.Equal(12, (int?)metadata["trace"]!["id"]);
        Assert.Equal("[null,true]", metadata["data"]![0]!["native"]!["precision"]!.ToJsonString());
        Assert.DoesNotContain("test-wai", output);
        var sent = Assert.Single(host.Requests, r => r.Path == Generation);
        Assert.Equal("vendor/Paint", (string?)sent.Body!["model"]);
        Assert.Equal(14, (int?)sent.Body["steps"]);
        Assert.Equal("[null,\"blue\"]", sent.Body["future"]!["color"]!.ToJsonString());
        AssertAuth(sent, "wai");
        var download = Assert.Single(host.Requests, r => r.Host == "assets.wai.test");
        Assert.False(download.Headers.ContainsKey("Authorization"));
        Assert.False(download.Headers.ContainsKey("x-wai-key"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Wai_native_images_support_buffered_and_streaming_generation_and_multipart_edits(bool edit, bool stream)
    {
        await using var host = await Start(ImageReply);
        var path = edit ? Edit : Generation;
        using var form = new MultipartFormDataContent();
        var image = new ByteArrayContent([1, 2, 3]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "image[]", "fixture.png");
        form.Add(new StringContent("wai/vendor/Paint"), "model");
        form.Add(new StringContent("paint"), "prompt");
        form.Add(new StringContent(stream ? "true" : "false"), "stream");
        form.Add(new StringContent("""{"future":{"color":[null,"blue"]},"model":"forged","stream":false}"""), "wai");
        using var response = edit ? await host.PostFormAsync(path, form, Key("wai"))
            : await host.PostAsync(path, $$$"""{"model":"wai/vendor/Paint","prompt":"paint","stream":{{{(stream ? "true" : "false")}}},"wai":{"future":{"color":[null,"blue"]},"model":"forged","stream":false}}""", Key("wai"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("AQID", output);
        Assert.Contains(stream ? "native_stage" : "providerMetadata", output);
        if (stream) Assert.Contains(edit ? "image_edit.completed" : "image_generation.completed", output);
        var sent = Assert.Single(host.Requests, r => r.Path == path);
        Assert.Equal(stream, sent.Stream);
        AssertAuth(sent, "wai");
        Assert.DoesNotContain("forged", sent.RawBody);
        if (edit)
        {
            Assert.Contains("name=image;", sent.RawBody);
            Assert.Contains("filename=fixture.png", sent.RawBody);
            Assert.Contains("name=future", sent.RawBody);
        }
        else Assert.Equal("[null,\"blue\"]", sent.Body!["future"]!["color"]!.ToJsonString());
    }

    [Fact]
    public async Task Wai_sdk_image_edit_keeps_native_settings_and_returns_inline_media()
    {
        await using var host = await Start(ImageReply);
        using var response = await host.PostAsync("/api/images", """
            {"model":"wai/vendor/Paint","prompt":"paint","seed":52,"aspectRatio":"16:9",
             "files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"wai":{"quality":"high","steps":14,"guidance_scale":1.25,"future":[null,true]}}}
            """, Key("wai"));
        var result = await Body(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(12, (int?)result["providerMetadata"]!["wai"]!["trace"]!["id"]);
        Assert.Equal("aspectRatio", (string?)Assert.Single(result["warnings"]!.AsArray())!["feature"]);
        var edit = Assert.Single(host.Requests, r => r.Path == Edit);
        Assert.Contains("name=guidance_scale", edit.RawBody);
        Assert.Contains("1.25", edit.RawBody);
        Assert.Contains("[null,true]", edit.RawBody);
        Assert.Contains("name=seed", edit.RawBody);
        Assert.DoesNotContain("aspect_ratio", edit.RawBody);
    }

    [Fact]
    public async Task Wai_native_url_output_is_returned_only_when_requested()
    {
        await using var host = await Start(ImageReply);
        using var response = await host.PostAsync(Generation,
            """{"model":"wai/vendor/Paint","prompt":"paint","response_format":"url"}""", Key("wai"));
        var result = await Body(response);
        Assert.Equal("https://assets.wai.test/render.png?ticket=example", (string?)result["data"]![0]!["url"]);
        Assert.Equal(Generation, Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Invalid_image_payload_is_rejected_and_upstream_rate_limit_is_not_a_success()
    {
        await using var host = await Start(request => request.Path == Generation
            ? FixtureHost.Json("""{"data":[{"b64_json":"not base64"}]}""")
            : FixtureHost.Json("""{"error":{"message":"rate limited"}}""", HttpStatusCode.TooManyRequests));
        using var invalid = await host.PostAsync(Generation, """{"model":"wai/vendor/Paint","prompt":"paint"}""", Key("wai"));
        Assert.Equal(HttpStatusCode.BadGateway, invalid.StatusCode);
        using var limited = await host.PostAsync(Chat, """{"model":"ultrasafe/vendor/Chat","messages":[{"role":"user","content":"hi"}]}""", Key("ultrasafe"));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    private static HttpResponseMessage ImageReply(FixtureHost.UpstreamRequest request)
    {
        if (request.Host == "assets.wai.test")
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };
        if (request.Path == "/v1/models") return FixtureHost.Json(WaiModels);
        if (!request.Stream) return FixtureHost.Json(ImageResult);
        var type = request.Path == Edit ? "image_edit" : "image_generation";
        return FixtureHost.Sse($$$"""{"type":"{{{type}}}.partial_image","b64_json":"AQI=","partial_image_index":0,"native_stage":{"phase":1}}""",
            $$$"""{"type":"{{{type}}}.completed","b64_json":"AQID","native_stage":{"phase":2}}""", "[DONE]");
    }

    private static void AssertAuth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal(provider switch { "ultrasafe" => "api.us.tech", "xalen" => "api.xalen.io", _ => "api.w.ai" }, request.Host);
        if (provider == "ultrasafe")
        {
            Assert.Equal("test-ultrasafe", request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
        }
        else Assert.Equal("Bearer test-" + provider, request.Headers["Authorization"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply, configure: services => services.AddUltraSafe().AddXALEN().AddWAI(),
            additionalHttpClients: ["ultrasafe", "xalen", "wai", "wai-assets"]);

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"test-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
