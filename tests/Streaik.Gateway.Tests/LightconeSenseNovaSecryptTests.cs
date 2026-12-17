using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Lightcone;
using Streaik.Providers.Secrypt;
using Streaik.Providers.SenseNova;

namespace Streaik.Gateway.Tests;

public sealed class LightconeSenseNovaSecryptTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Generations = "/v1/images/generations", Edits = "/v1/images/edits";
    private const string Future = """{"nested":[null,0,false,{"empty":[]}]}""";
    private const string SenseModels = """
        {"data":[{"id":"vendor/Model","input_modalities":["text"],"output_modalities":["text"],"context_window":8192},
                 {"id":"vendor/Canvas","input_modalities":["text","image"],"output_modalities":["image"]},
                 {"id":"vendor/Canvas","output_modalities":["image"]},
                 {"id":"voice","input_modalities":["text"],"output_modalities":["audio"]},
                 {"id":"retired","output_modalities":["image"],"active":false}]}
        """;

    [Fact]
    public async Task Discovery_preserves_model_ids_and_distinguishes_sensenova_modalities()
    {
        await using var host = await Start(Reply);
        using var anonymous = await host.GetAsync("/v1/models");
        var visible = await GatewayTests.Success(anonymous);
        Assert.Contains("secrypt/vendor/Model", visible);
        Assert.DoesNotContain("lightcone/", visible);
        Assert.DoesNotContain("sensenova/", visible);
        Assert.Equal("secrypt.space", Assert.Single(host.Requests).Host);

        using var authorized = await host.GetAsync("/v1/models", Key("lightcone"), Key("sensenova"), Key("secrypt"));
        var models = (await Body(authorized))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Contains("lightcone/vendor/Model", models.Keys);
        Assert.Equal("language", (string?)models["sensenova/vendor/Model"]!["type"]);
        Assert.Equal(8192, (int?)models["sensenova/vendor/Model"]!["context_window"]);
        Assert.Equal("image", (string?)models["sensenova/vendor/Canvas"]!["type"]);
        Assert.DoesNotContain("sensenova/voice", models.Keys);
        Assert.DoesNotContain("sensenova/retired", models.Keys);
        Assert.Equal("Bearer lightcone-fixture", Assert.Single(host.Requests, request => request.Host == "api.tzafon.ai").Headers["Authorization"]);
        Assert.Equal("Bearer sensenova-fixture", Assert.Single(host.Requests, request => request.Host == "token.sensenova.cn").Headers["Authorization"]);
        Assert.All(host.Requests.Where(request => request.Host == "secrypt.space"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData("lightcone", Chat, Chat, false)]
    [InlineData("lightcone", Chat, Chat, true)]
    [InlineData("lightcone", Responses, Responses, false)]
    [InlineData("lightcone", Responses, Responses, true)]
    [InlineData("lightcone", Messages, Chat, true)]
    [InlineData("lightcone", Vercel, Chat, true)]
    [InlineData("secrypt", Chat, Chat, false)]
    [InlineData("secrypt", Responses, Chat, true)]
    [InlineData("secrypt", Messages, Chat, false)]
    [InlineData("secrypt", Vercel, Chat, true)]
    [InlineData("sensenova", Chat, Chat, true)]
    [InlineData("sensenova", Responses, Chat, false)]
    [InlineData("sensenova", Messages, Chat, true)]
    [InlineData("sensenova", Vercel, Chat, true)]
    public async Task Text_routes_keep_raw_native_fields_and_protect_routing(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start(Reply);
        var request = Turn(route);
        request["model"] = $"{provider}/vendor/Model";
        if (route != Vercel) request["stream"] = stream;
        var native = new JsonObject { ["future"] = JsonNode.Parse(Future), ["model"] = "wrong", ["stream"] = !stream, ["authorization"] = "wrong" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = native };
        else if (route == upstream) request["providerOptions"] = new JsonObject { [provider] = native };
        else request[provider] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        var call = Assert.Single(host.Requests, entry => entry.Method == "POST");
        Assert.Equal(upstream, call.Path);
        Assert.Equal(provider switch { "lightcone" => "api.tzafon.ai", "sensenova" => "token.sensenova.cn", _ => "secrypt.space" }, call.Host);
        Assert.Equal($"Bearer {provider}-fixture", call.Headers["Authorization"]);
        Assert.Equal(stream, call.Stream);
        Assert.Equal(stream, (bool?)call.Body!["stream"]);
        Assert.Equal("vendor/Model", (string?)call.Body["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), call.Body["future"]));
        foreach (var name in new[] { provider, "providerOptions", "providerMetadata", "authorization" }) Assert.Null(call.Body[name]);
    }

    [Fact]
    public async Task Native_lightcone_responses_still_require_inline_history()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"lightcone/vendor/Model","input":"next turn","previous_response_id":"resp_native"}
            """, Key("lightcone"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SenseNova_only_keeps_urls_for_explicit_url_requests(bool useUrl)
    {
        const string remote = "https://assets.example.com/image.webp?sig=fixture";
        await using var host = await Start(request => request.Host == "assets.example.com"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/webp") } }
            }
            : FixtureHost.Json($$"""
                {"created":1700000000,"output_format":"webp","data":[{"url":"{{remote}}","diagnostics":{{Future}}}],"future_response":{{Future}}}
                """));
        using var response = await host.PostAsync(Generations, $$"""
            {"model":"sensenova/vendor/Canvas","prompt":"draw a bird","sensenova":{"future":{{Future}},"response_format":"{{(useUrl ? "url" : "b64_json")}}","model":"wrong","stream":true} }
            """, Key("sensenova"));
        var body = await Body(response);
        var call = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Generations, call.Path);
        Assert.Equal("vendor/Canvas", (string?)call.Body!["model"]);
        Assert.Equal(useUrl ? "url" : "b64_json", (string?)call.Body["response_format"]);
        Assert.False((bool?)call.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), call.Body["future"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), body["providerMetadata"]!["sensenova"]!["data"]![0]!["diagnostics"]));
        Assert.Null(body["providerMetadata"]!["sensenova"]!["data"]![0]!["url"]);
        var image = body["data"]![0]!;
        if (useUrl)
        {
            Assert.Equal(remote, (string?)image["url"]);
            Assert.Single(host.Requests);
        }
        else
        {
            Assert.Equal("AQID", (string?)image["b64_json"]);
            Assert.Null(image["url"]);
            Assert.False(Assert.Single(host.Requests, request => request.Method == "GET").Headers.ContainsKey("Authorization"));
        }
    }

    [Fact]
    public async Task SenseNova_routes_discovered_image_models_and_accepts_multipart_edits_as_json()
    {
        await using var host = await Start(Reply);
        var turn = Turn(Vercel);
        turn["model"] = "sensenova/vendor/Canvas";
        using var chat = await host.PostAsync(Vercel, turn.ToJsonString(), Key("sensenova"));
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Contains(host.Requests, request => request.Path == Generations);
        Assert.DoesNotContain(host.Requests, request => request.Path == Chat);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("sensenova/vendor/Canvas", Encoding.UTF8), "model");
        form.Add(new StringContent("change the color", Encoding.UTF8), "prompt");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }, "image", "input.png");
        using var edit = await host.PostFormAsync(Edits, form, Key("sensenova"));
        Assert.Equal("AQID", (string?)(await Body(edit))["data"]![0]!["b64_json"]);
        var call = Assert.Single(host.Requests, request => request.Path == Edits);
        Assert.Equal("data:image/png;base64,AQID", (string?)call.Body!["images"]![0]!["image_url"]);
        Assert.Equal("b64_json", (string?)call.Body["response_format"]);
    }

    [Fact]
    public async Task SenseNova_Vercel_image_options_keep_native_fields_and_warn_on_unsupported_convenience_options()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/api/images", $$"""
            {"model":"sensenova/vendor/Canvas","prompt":"edit this","files":[{"type":"url","url":"https://example.com/a.png"}],"seed":123,"aspectRatio":"1:1",
             "providerOptions":{"sensenova":{"future":{{Future}}} } }
            """, Key("sensenova"));
        var result = await Body(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        var features = result["warnings"]!.AsArray().Select(warning => (string?)warning!["feature"]);
        Assert.Contains("seed", features);
        Assert.Contains("aspectRatio", features);
        var call = Assert.Single(host.Requests);
        Assert.Equal(Edits, call.Path);
        Assert.Equal("https://example.com/a.png", (string?)call.Body!["images"]![0]!["image_url"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), call.Body["future"]));
        Assert.Null(call.Body["seed"]);
        Assert.Null(call.Body["aspect_ratio"]);
    }

    [Theory]
    [InlineData("""{"images":[{"image_url":"https://example.com/a.png"}],"mask":{"image_url":"https://example.com/m.png"}}""", HttpStatusCode.UnprocessableEntity)]
    [InlineData("""{"images":[{"file_id":"file_1"}]}""", HttpStatusCode.BadRequest)]
    public async Task SenseNova_rejects_unsupported_edit_inputs_before_upstream(string fields, HttpStatusCode status)
    {
        await using var host = await Start(Reply);
        var body = JsonNode.Parse(fields)!.AsObject();
        body["model"] = "sensenova/vendor/Canvas";
        body["prompt"] = "edit";
        using var response = await host.PostAsync(Edits, body.ToJsonString(), Key("sensenova"));
        Assert.Equal(status, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static JsonObject Turn(string route) => JsonNode.Parse(route switch
    {
        Responses => """{"input":"Hi"}""",
        Messages => """{"max_tokens":16,"messages":[{"role":"user","content":"Hi"}]}""",
        Vercel => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""",
        _ => """{"messages":[{"role":"user","content":"Hi"}]}"""
    })!.AsObject();

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("token.sensenova.cn", "/v1/models") => FixtureHost.Json(SenseModels),
        ("token.sensenova.cn", Generations or Edits) => FixtureHost.Json("""{"created":1700000000,"output_format":"png","data":[{"b64_json":"AQID"}]}"""),
        _ => FixtureHost.Reply(request)
    };

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddLightcone().AddSenseNova().AddSecrypt(),
            configureHost: host => host.Configuration["Providers:secrypt:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["lightcone", "sensenova", "sensenova-assets", "secrypt"]);
}
