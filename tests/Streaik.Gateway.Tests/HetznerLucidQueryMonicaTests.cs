using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class HetznerLucidQueryMonicaTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Source = "https://source.example/source.png", Asset = "https://assets.example/result.webp?signature=private-asset";
    private static readonly (string, string) Hetzner = ("X-Hetzner-Key", "hetzner-fixture");
    private static readonly (string, string) LucidQuery = ("X-LucidQuery-Key", "lucidquery-fixture");
    private static readonly (string, string) Monica = ("X-Monica-Key", "monica-fixture");

    [Fact]
    public async Task Models_use_authenticated_discovery_and_documented_monica_routes()
    {
        await using var host = await Start(request => request.Host switch
        {
            "inference.hetzner.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","owned_by":"vendor","max_model_len":131072}]}"""),
            "api.lucidquery.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"labs"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Hetzner, LucidQuery, Monica);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(131072, (int?)models["hetzner/vendor/Chat"]!["context_window"]);
        Assert.Equal("labs", (string?)models["lucidquery/vendor/Model"]!["owned_by"]);
        Assert.Equal("language", (string?)models["monica/claude-sonnet-4-6"]!["type"]);
        Assert.Equal("image", (string?)models["monica/removebg"]!["type"]);
        Assert.Equal(11, models.Count(pair => pair.Key.StartsWith("monica/", StringComparison.Ordinal) && (string?)pair.Value!["type"] == "image"));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal(("GET", "/v1/models"), (request.Method, request.Path)));
        Assert.Equal("Bearer hetzner-fixture", Assert.Single(host.Requests, request => request.Host == "inference.hetzner.com").Headers["Authorization"]);
        Assert.Equal("Bearer lucidquery-fixture", Assert.Single(host.Requests, request => request.Host == "api.lucidquery.com").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("hetzner", Chat, false)]
    [InlineData("hetzner", Chat, true)]
    [InlineData("hetzner", Messages, false)]
    [InlineData("hetzner", Responses, true)]
    [InlineData("hetzner", Web, true)]
    [InlineData("lucidquery", Chat, false)]
    [InlineData("lucidquery", Chat, true)]
    [InlineData("lucidquery", Messages, true)]
    [InlineData("lucidquery", Responses, false)]
    [InlineData("lucidquery", Web, true)]
    [InlineData("monica", Chat, false)]
    [InlineData("monica", Chat, true)]
    [InlineData("monica", Messages, true)]
    [InlineData("monica", Responses, false)]
    [InlineData("monica", Web, true)]
    public async Task Chat_adapters_forward_native_options_and_keep_unknown_response_fields(string provider, string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var (key, domain, model) = provider switch
        {
            "hetzner" => (Hetzner, "inference.hetzner.com", "vendor/Chat"),
            "lucidquery" => (LucidQuery, "api.lucidquery.com", "vendor/Chat"),
            _ => (Monica, "openapi.monica.im", "gpt-4.1")
        };
        var request = GatewayTests.Request(route, $"{provider}/{model}", stream);
        var options = JsonNode.Parse("""{"native_option":{"items":[0,false,null]},"model":"ignored","stream":false,"authorization":"ignored"}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["private"] = true } };
        else request[provider] = options;

        using var response = await host.PostAsync(route, request.ToJsonString(), key, ("X-Unrelated-Key", "not-for-this-provider"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal((domain, Chat), (sent.Host, sent.Path));
        Assert.Equal($"Bearer {key.Item2}", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-Unrelated-Key"));
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["native_option"]!["items"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["private"]);
        Assert.Equal(stream, sent.Stream);
    }

    [Theory]
    [InlineData("hetzner", "vendor/Chat")]
    [InlineData("lucidquery", "vendor/Chat")]
    [InlineData("monica", "gpt-4.1")]
    public async Task Responses_keeps_image_inputs_for_upstream_model_validation(string provider, string model)
    {
        await using var host = await Start(FixtureHost.Reply);
        var key = provider switch { "hetzner" => Hetzner, "lucidquery" => LucidQuery, _ => Monica };
        using var response = await host.PostAsync(Responses, $$$"""
            {"model":"{{{provider}}}/{{{model}}}","input":[{"role":"user","content":[
              {"type":"input_text","text":"describe this"},{"type":"input_image","image_url":"{{{Source}}}"}]}]}
            """, key);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Chat, sent.Path);
        var parts = sent.Body!["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("describe this", (string?)parts[0]!["text"]);
        Assert.Equal(Source, (string?)parts[1]!["image_url"]!["url"]);
    }

    [Theory]
    [InlineData("flux-pro-1.0", "gen/flux", "flux_pro", "num_outputs")]
    [InlineData("flux-dev-1.0", "gen/flux", "flux_dev", "num_outputs")]
    [InlineData("flux_schnell", "gen/flux", "flux_schnell", "num_outputs")]
    [InlineData("stable-diffusion-xl-1.0", "gen/sd", "sdxl", "num_outputs")]
    [InlineData("stable-diffusion-3-large", "gen/sd", "sd3", "num_outputs")]
    [InlineData("stable-diffusion-3.5-large", "gen/sd", "sd3_5", "num_outputs")]
    [InlineData("dall-e-3", "gen/dalle", "dall-e-3", "n")]
    [InlineData("playground-v2.5", "gen/playground", "playground-v2-5", "count")]
    [InlineData("ideogram-v2", "gen/ideogram", "V_2", null)]
    public async Task Media_generation_maps_parameters_and_inlines_results(string model, string endpoint, string native, string? countField)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return AssetResponse(request);
            AssertMonica(request, endpoint);
            Assert.Equal(native, (string?)request.Body!["model"]);
            Assert.Equal("paint a cat", (string?)request.Body["prompt"]);
            if (countField is not null) Assert.Equal(1, (int?)request.Body[countField]);
            else Assert.Equal("ASPECT_16_9", (string?)request.Body["aspect_ratio"]);
            Assert.Equal("[0,false,null]", request.Body["future"]!["items"]!.ToJsonString());
            Assert.Null(request.Body["providerOptions"]);
            Assert.Null(request.Body["api_key"]);
            return FixtureHost.Json($$$"""{"data":[{"url":"{{{Asset}}}","future":{"value":0}}],"diagnostics":{"trace":[true,null]},"api_key":"monica-fixture"}""");
        });
        using var response = await host.PostAsync("/v1/images/generations", $$$$"""
            {"model":"monica/{{{{model}}}}","prompt":"paint a cat","n":1,"providerOptions":{"monica":
            {"future":{"items":[0,false,null]},"aspect_ratio":"16:9","model":"ignored","prompt":"ignored","api_key":"ignored"}}}
            """, Monica);
        var result = await Body(response);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("webp", (string?)result["output_format"]);
        Assert.Equal("[true,null]", result["providerMetadata"]!["monica"]!["diagnostics"]!["trace"]!.ToJsonString());
        Assert.DoesNotContain("private-asset", result.ToJsonString());
        Assert.DoesNotContain("monica-fixture", result.ToJsonString());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Vercel_images_and_chat_accept_promptless_tools_with_provider_options_or_references()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return AssetResponse(request);
            Assert.Equal(Source, (string?)request.Body!["image"]);
            Assert.Null(request.Body["prompt"]);
            if (request.Path == "/v1/image/tool/upscale")
            {
                AssertMonica(request, "tool/upscale");
                Assert.Equal(2, (int?)request.Body["scale"]);
                Assert.Equal("[false,null]", request.Body["future"]!.ToJsonString());
            }
            else AssertMonica(request, "tool/removebg");
            return FixtureHost.Json($$$"""{"image":"{{{Asset}}}","native_result":{"status":"ok"}}""");
        });
        using var images = await host.PostAsync("/api/images", $$$"""
            {"model":"monica/upscale","providerOptions":{"monica":{"image":"{{{Source}}}","scale":2,"future":[false,null]}} }
            """, Monica);
        var result = await Body(images);
        Assert.Contains("AQID", result["images"]!.ToJsonString());
        Assert.Equal("ok", (string?)result["providerMetadata"]!["monica"]!["native_result"]!["status"]);
        using var chat = await host.PostAsync(Web, $$"""
            {"model":"monica/removebg","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"image/png","url":"{{Source}}"}]}]}
            """, Monica);
        var stream = await GatewayTests.Success(chat);
        Assert.Contains("edit_image", stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("native_result", stream);
    }

    [Fact]
    public async Task Native_edits_accept_url_references_and_reject_uploads_without_contacting_monica()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return AssetResponse(request);
            AssertMonica(request, "tool/removebg");
            Assert.Equal(Source, (string?)request.Body!["image"]);
            return FixtureHost.Json($$"""{"image":"{{Asset}}"}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"monica/removebg","images":[{"image_url":"{{Source}}"}]}
            """, Monica);
        Assert.Equal("AQID", (string?)(await Body(response))["data"]![0]!["b64_json"]);
        using var invalid = await host.PostAsync("/v1/images/edits", """
            {"model":"monica/removebg","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Monica);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"url":"https://127.0.0.1/image.png"}]}""")]
    public async Task Invalid_monica_results_are_rejected_without_fetching_assets(string body)
    {
        await using var host = await Start(_ => FixtureHost.Json(body));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"monica/flux-dev-1.0","prompt":"cat"}""", Monica);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddHetzner().AddLucidQuery().AddMonica().AddStreaikReferences(),
            additionalHttpClients: ["hetzner", "lucidquery", "monica", "monica-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static void AssertMonica(FixtureHost.UpstreamRequest request, string endpoint)
    {
        Assert.Equal(("openapi.monica.im", "/v1/image/" + endpoint), (request.Host, request.Path));
        Assert.Equal("Bearer monica-fixture", request.Headers["Authorization"]);
    }

    private static HttpResponseMessage AssetResponse(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("GET", request.Method);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("X-Monica-Key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/webp") } } };
    }
}
