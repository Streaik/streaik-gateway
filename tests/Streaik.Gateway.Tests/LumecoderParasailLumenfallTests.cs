using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LumecoderParasailLumenfallTests
{
    private const string Lumecoder = "lumecoder", Parasail = "parasail", Lumenfall = "lumenfall";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Unknown = """{"MixedCase":[null,false,9007199254740993]}""";
    private const string Options = $$"""{"native_extra":{{Unknown}},"model":"forged","input":"forged","stream":false,"authorization":"forged"}""";

    [Fact]
    public async Task Models_keep_native_ids_and_modalities_without_sharing_credentials()
    {
        await using var host = await Start(Reply);
        using var response = await host.GetAsync("/v1/models", Key(Lumecoder), Key(Parasail), Key(Lumenfall));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("fixture", (string?)models["lumecoder/vendor/Model"]!["owned_by"]);
        Assert.Contains("parasail/vendor/Model", models.Keys);
        Assert.Equal("image", (string?)models["parasail/Shitao/OmniGen-v1"]!["type"]);
        Assert.Equal("image", (string?)models["parasail/Qwen/Qwen-Image-Edit"]!["type"]);
        Assert.Equal("image", (string?)models["lumenfall/vendor/design"]!["type"]);
        Assert.Equal("video", (string?)models["lumenfall/vendor/motion"]!["type"]);
        Assert.Equal("language", (string?)models["lumenfall/vendor/Model"]!["type"]);
        Assert.Equal(16384, (int?)models["lumenfall/vendor/Model"]!["context_window"]);
        Assert.DoesNotContain("lumenfall/vendor/audio", models.Keys);
        foreach (var provider in new[] { Lumecoder, Parasail, Lumenfall })
            Auth(Assert.Single(host.Requests, request => request.Host == $"api.{provider}.{(provider == Parasail ? "io" : provider == Lumenfall ? "ai" : "com")}"), provider);
        var publicCatalog = Assert.Single(host.Requests, request => request.Host == "openrouter.ai");
        Assert.Equal("/api/v1/models?output_modalities=all", publicCatalog.Path);
        Assert.False(publicCatalog.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(Lumecoder, Responses, Responses, false)]
    [InlineData(Lumecoder, Responses, Responses, true)]
    [InlineData(Lumecoder, Messages, Messages, false)]
    [InlineData(Lumecoder, Messages, Messages, true)]
    [InlineData(Lumecoder, Chat, Responses, false)]
    [InlineData(Lumecoder, Chat, Responses, true)]
    [InlineData(Lumecoder, Vercel, Responses, true)]
    [InlineData(Parasail, Chat, Chat, false)]
    [InlineData(Parasail, Chat, Chat, true)]
    [InlineData(Parasail, Responses, Responses, false)]
    [InlineData(Parasail, Responses, Responses, true)]
    [InlineData(Parasail, Messages, Chat, true)]
    [InlineData(Parasail, Vercel, Chat, true)]
    [InlineData(Lumenfall, Chat, Chat, false)]
    [InlineData(Lumenfall, Responses, Chat, true)]
    [InlineData(Lumenfall, Messages, Chat, false)]
    [InlineData(Lumenfall, Vercel, Chat, true)]
    public async Task Text_keeps_native_routes_or_existing_bridges_and_raw_options(string provider, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(Reply);
        var request = Turn(ingress, $"{provider}/vendor/Model", stream);
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(Options) };
        else request[provider] = JsonNode.Parse(Options);
        using var response = await host.PostAsync(ingress, request.ToJsonString(), Key(provider), ("X-OpenAI-Key", "unrelated-fixture"),
            ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress == upstream) Assert.Contains(ingress == Messages && stream ? "future_content" : "future_response", wire);
        if (ingress == Vercel) Assert.Contains("text-delta", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Auth(sent, provider);
        Assert.Equal(provider == Lumenfall ? "/openai" + upstream : upstream, sent.Path);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.NotEqual("forged", sent.Body["input"]?.ToJsonString().Trim('"'));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        Unchanged(sent.Body["native_extra"]);
        if (upstream == Messages) Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "openrouter.ai");
    }

    [Fact]
    public async Task Parasail_image_conditioning_uses_generation_with_inline_inputs_and_warnings()
    {
        await using var host = await Start(request => request.Path == "/v1/images/generations"
            ? FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"AQID"}],"usage":{"input_tokens":2},"diagnostics":{{Unknown}}}""") : Reply(request));
        using var response = await host.PostAsync("/api/images", $$"""
            {"model":"parasail/Qwen/Qwen-Image-Edit","prompt":"paint","size":"512x512","aspectRatio":"2:1","seed":3,
             "files":[{"type":"file","mediaType":"image/png","data":"AQID"}],"mask":{"type":"file","mediaType":"image/png","data":"AQID"},
             "providerOptions":{"parasail":{"native_extra":{{Unknown}},"model":"forged","image":["forged"],"authorization":"forged"} } }
            """, Key(Parasail));
        var result = await Body(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(2, (int?)result["usage"]!["inputTokens"]);
        Unchanged(result["providerMetadata"]![Parasail]!["diagnostics"]);
        Assert.Equal(new[] { "aspect_ratio", "mask", "seed" }, result["warnings"]!.AsArray().Select(warning => (string)warning!["feature"]!).Order());
        var sent = Assert.Single(host.Requests);
        Auth(sent, Parasail);
        Assert.Equal("Qwen/Qwen-Image-Edit", (string?)sent.Body!["model"]);
        Assert.Equal("AQID", (string?)sent.Body["image"]![0]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.Null(sent.Body["aspect_ratio"]);
        Assert.Null(sent.Body["seed"]);
        Assert.Null(sent.Body["authorization"]);
        Unchanged(sent.Body["native_extra"]);
        using var promptOnly = await host.PostAsync("/api/images", """{"model":"parasail/Shitao/OmniGen-v1","prompt":"paint"}""", Key(Parasail));
        await GatewayTests.Success(promptOnly);
        Assert.Null(host.Requests.Last().Body!["image"]);
    }

    [Fact]
    public async Task Lumenfall_images_route_by_modality_and_keep_batch_metadata_and_multipart_masks()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/openai/v1/images/generations" or "/openai/v1/images/edits" => FixtureHost.Json($$"""
                {"created":1,"data":[{"url":"https://cdn.example/pic.png"},{"b64_json":"BAUG"}],"usage":{"prompt_tokens":2},"metadata":{"cost":0.03},"diagnostics":{{Unknown}}}
                """),
            "/pic.png" => Binary("image/png"),
            _ => Reply(request)
        });
        using var chat = await host.PostAsync(Vercel, Turn(Vercel, "lumenfall/vendor/design", true).ToJsonString(), Key(Lumenfall));
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Contains(host.Requests, request => request.Path == "/openai/v1/images/generations");
        Assert.DoesNotContain(host.Requests, request => request.Path == "/openai/v1/chat/completions");

        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"lumenfall/vendor/design","prompt":"paint","stream":true,"images":[{"image_url":"data:image/png;base64,AQID"}],
             "mask":{"image_url":"data:image/png;base64,AQID"},
             "providerOptions":{"lumenfall":{"quality":"high","model":"forged","native_extra":{{Unknown}},"authorization":"forged"} } }
            """, Key(Lumenfall));
        var wire = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("BAUG", wire);
        Assert.Contains("diagnostics", wire);
        var sent = Assert.Single(host.Requests, request => request.Path == "/openai/v1/images/edits");
        Assert.False(sent.Stream);
        Assert.Contains("filename=image.png", sent.RawBody);
        Assert.Contains("filename=mask.png", sent.RawBody);
        Assert.Contains("high", sent.RawBody);
        Assert.Contains(Unknown, sent.RawBody);
        Assert.DoesNotContain("forged", sent.RawBody);
        Assert.DoesNotContain("name=stream", sent.RawBody);
        Assert.All(host.Requests.Where(request => request.Host == "cdn.example"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task Lumenfall_video_supports_stateless_pending_completed_and_failed_operations()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/openai/v1/videos" => FixtureHost.Json($$"""{"id":"video_1","status":"queued","native":{{Unknown}}}"""),
            "/openai/v1/videos/video_1" => ++polls switch
            {
                1 => FixtureHost.Json("""{"status":"running","progress":42}"""),
                2 => FixtureHost.Json("""{"status":"completed","output":[{"url":"https://cdn.example/one.mp4?token=fixture"},"https://cdn.example/two.webm"],"diagnostics":{"frames":4}}"""),
                _ => FixtureHost.Json("""{"status":"failed","error":{"message":"could not render"}}""")
            },
            "/one.mp4?token=fixture" => Binary("video/mp4"),
            "/two.webm" => Binary("video/webm"),
            _ => Reply(request)
        });
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"lumenfall/vendor/motion","prompt":"clouds","duration":4,"n":6,
             "providerOptions":{"lumenfall":{"native_extra":{{Unknown}},"model":"forged","seconds":"8","authorization":"forged"} } }
            """, Key(Lumenfall));
        var job = await Body(start);
        Unchanged(job["providerMetadata"]![Lumenfall]!["native"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("vendor/motion", (string?)sent.Body!["model"]);
        Assert.Equal("4", (string?)sent.Body["seconds"]);
        Assert.Equal(4, (int?)sent.Body["n"]);
        Assert.Null(sent.Body["authorization"]);
        Unchanged(sent.Body["native_extra"]);

        var url = $"/api/videos/{(string?)job["operation"]}";
        using var pending = await host.GetAsync(url, Key(Lumenfall));
        Assert.Equal(42, (int?)(await Body(pending))["providerMetadata"]![Lumenfall]!["progress"]);
        using var completed = await host.GetAsync(url, Key(Lumenfall));
        var result = await Body(completed);
        Assert.Equal("lumenfall/vendor/motion", (string?)result["response"]!["modelId"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![1]!["mediaType"]);
        Assert.Equal(4, (int?)result["providerMetadata"]![Lumenfall]!["diagnostics"]!["frames"]);
        Assert.DoesNotContain("token=fixture", result.ToJsonString());
        using var failed = await host.GetAsync(url, Key(Lumenfall));
        Assert.Equal("could not render", (string?)(await Body(failed))["error"]);

        using var imageStart = await host.PostAsync("/api/videos", $$"""
            {"model":"lumenfall/vendor/motion","prompt":"animate","image":{"type":"file","data":"AQID","mediaType":"image/png"},
             "providerOptions":{"lumenfall":{"input_reference":[{"image_url":"https://example.com/ref.png"}],"native_extra":{{Unknown}} } } }
            """, Key(Lumenfall));
        await GatewayTests.Success(imageStart);
        var form = host.Requests.Last().RawBody;
        Assert.Contains("filename=input_reference.png", form);
        Assert.Contains("https://example.com/ref.png", form);
        Assert.Contains(Unknown, form);
        Assert.All(host.Requests.Where(request => request.Host == "api.lumenfall.ai"), request => Auth(request, Lumenfall));
        Assert.All(host.Requests.Where(request => request.Host == "cdn.example"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddLumecoder().AddParasail().AddLumenfall().AddStreaikReferences(),
            additionalHttpClients: [Lumecoder, Parasail, Lumenfall, "lumenfall-language-catalog", "lumenfall-assets"]);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/openai/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/design","modes":["text-to-vector"]},{"id":"vendor/motion","tags":["video-generation"]}]}"""),
        "/api/v1/models?output_modalities=all" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","context_length":16384,"architecture":{"output_modalities":["text"]}},{"id":"vendor/audio","architecture":{"output_modalities":["audio"]}}]}"""),
        _ => FixtureHost.Reply(request.Path.StartsWith("/openai/", StringComparison.Ordinal) ? request with { Path = request.Path[7..] } : request)
    };

    private static JsonObject Turn(string path, string model, bool stream) => (JsonObject)JsonNode.Parse(path switch
    {
        Responses => $$"""{"model":"{{model}}","input":"hi","stream":{{stream.ToString().ToLowerInvariant()}}}""",
        Messages => $$"""{"model":"{{model}}","max_tokens":32,"messages":[{"role":"user","content":"hi"}],"stream":{{stream.ToString().ToLowerInvariant()}}}""",
        Vercel => $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
        _ => $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}],"stream":{{stream.ToString().ToLowerInvariant()}}}"""
    })!;

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", provider + "-fixture");
    private static void Auth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal("Bearer " + Key(provider).Item2, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("X-OpenAI-Key"));
    }

    private static void Unchanged(JsonNode? value) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), value));
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };
}
