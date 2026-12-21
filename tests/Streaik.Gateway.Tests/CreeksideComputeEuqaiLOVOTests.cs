using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Streaik.Gateway.Tests;

public class CreeksideComputeEuqaiLOVOTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string WebChat = "/api/chat";
    private const string Images = "/v1/images/generations";
    private const string Speech = "/api/speech";
    private const string Tts = "/api/v1/tts/sync";
    private const string Native = """{"future":{"values":[null,false,9007199254740993]},"model":"wrong","authorization":"wrong","stream":"wrong"}""";
    private static readonly (string, string) CreeksideKey = ("X-CreeksideCompute-Key", "fixture-creekside");
    private static readonly (string, string) EuqaiKey = ("X-Euqai-Key", "fixture-euqai");

    [Fact]
    public async Task Models_include_private_dynamic_discovery_and_the_legacy_static_catalog()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.creeksidecompute.ai", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"creeksidecompute/vendor/Model","name":"Vendor Model","owned_by":"Vendor","context_window":1024,"max_output_tokens":128,"created":123,"description":"A model"}]}
                """),
            _ => throw new InvalidOperationException(request.Host + request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", EuqaiKey, CreeksideKey);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("Vendor Model", (string?)models["creeksidecompute/vendor/Model"]!["name"]);
        Assert.Equal(128, (int?)models["creeksidecompute/vendor/Model"]!["max_tokens"]);
        Assert.Equal(1024, (int?)models["creeksidecompute/vendor/Model"]!["context_window"]);
        Assert.Equal("image", (string?)models["euqai/flux-schnell"]!["type"]);
        Assert.Equal("language", (string?)models["euqai/euqai-fusion-v1"]!["type"]);
        Assert.Equal("Bearer fixture-creekside", Assert.Single(host.Requests, request => request.Host == "api.creeksidecompute.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false, Chat)]
    [InlineData(Chat, true, Chat)]
    [InlineData(Responses, false, Responses)]
    [InlineData(Responses, true, Responses)]
    [InlineData(Messages, false, Messages)]
    [InlineData(Messages, true, Messages)]
    [InlineData(WebChat, true, Responses)]
    public async Task Creekside_preserves_the_native_text_routes_and_extension_fields(string route, bool stream, string upstream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, TextRequest(route, "creeksidecompute", stream), CreeksideKey, EuqaiKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.creeksidecompute.ai", upstream), (sent.Host, sent.Path));
        Assert.Equal("Bearer fixture-creekside", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-Euqai-Key"));
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (upstream == Chat && stream) Assert.True((bool?)sent.Body!["stream_options"]?["include_usage"]);
        Assert.Equal(stream, sent.Stream);
        AssertNativeOptions(sent.Body!);
        if (route != WebChat) Assert.Contains(route == Messages && stream ? "future_content" : "future_response", wire);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(WebChat, true)]
    public async Task Euqai_text_uses_the_existing_chat_bridge(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, TextRequest(route, "euqai", stream), EuqaiKey, CreeksideKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.euqai.eu", Chat, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal("Bearer fixture-euqai", sent.Headers["Authorization"]);
        AssertNativeOptions(sent.Body!);
    }

    [Fact]
    public async Task Euqai_sdk_generates_inline_images_and_passes_native_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"created":123,"data":[{"b64_json":"aW1hZ2U=","native_image":false}],"trace":{"values":[null,false,9007199254740993]}}
            """));
        using var response = await host.PostAsync("/api/images", $$$"""
            {"model":"euqai/flux-schnell","prompt":"forest","n":2,"seed":4,"aspectRatio":"16:9","providerOptions":{"euqai":{{{Native}}} }}
            """, EuqaiKey);
        var body = await Body(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.euqai.eu", Images), (sent.Host, sent.Path));
        Assert.Equal("Bearer fixture-euqai", sent.Headers["Authorization"]);
        Assert.Equal("flux-schnell", (string?)sent.Body!["model"]);
        Assert.Equal("1920x1080", (string?)sent.Body["size"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.Equal("[null,false,9007199254740993]", sent.Body["future"]?["values"]?.ToJsonString());
        Assert.False(sent.Body.AsObject().ContainsKey("seed"));
        Assert.False(sent.Body.AsObject().ContainsKey("n"));
        Assert.Equal("data:image/png;base64,aW1hZ2U=", (string?)body["images"]?[0]);
        var metadata = body["providerMetadata"]?["euqai"];
        Assert.Equal("[null,false,9007199254740993]", metadata?["trace"]?["values"]?.ToJsonString());
        Assert.False((bool?)metadata?["data"]?[0]?["native_image"]);
        Assert.DoesNotContain("b64_json", metadata!.ToJsonString());
        Assert.Equal(2, body["warnings"]!.AsArray().Count);
    }

    [Fact]
    public async Task Euqai_native_image_stream_emits_every_batch_completion()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"data":[{"b64_json":"YQ=="},{"b64_json":"Yg=="}],"trace":{"batch":7}}
            """));
        using var response = await host.PostAsync(Images, """
            {"model":"euqai/flux-schnell","prompt":"forest","n":2,"stream":true,"euqai":{"native_seed":null}}
            """, EuqaiKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("YQ==", wire);
        Assert.Contains("Yg==", wire);
        Assert.Contains("\"trace\":{\"batch\":7}", wire);
        var sent = Assert.Single(host.Requests);
        Assert.False(sent.Stream);
        Assert.Equal(2, (int?)sent.Body!["n"]);
        Assert.True(sent.Body.AsObject().ContainsKey("native_seed"));
        Assert.False(sent.Body.AsObject().ContainsKey("stream"));
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"euqai/flux-schnell","prompt":"edit","images":[{"image_url":"https://example.test/input.png"}]}
            """, EuqaiKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Single(host.Requests);
    }

    private static void AssertNativeOptions(JsonNode body)
    {
        Assert.Equal("vendor/Model", (string?)body["model"]);
        Assert.Equal("[null,false,9007199254740993]", body["future"]?["values"]?.ToJsonString());
        Assert.False(body.AsObject().ContainsKey("authorization"));
        Assert.DoesNotContain("wrong", body.ToJsonString());
    }

    private static string TextRequest(string route, string provider, bool stream)
    {
        var settings = route switch
        {
            Responses => "\"input\":\"test\"",
            WebChat => """ "messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"test"}]}] """,
            Messages => """ "max_tokens":32,"messages":[{"role":"user","content":"test"}] """,
            _ => """ "messages":[{"role":"user","content":"test"}] """
        };
        var options = route == WebChat ? $"\"providerMetadata\":{{\"{provider}\":{Native}}}" : $"\"{provider}\":{Native}";
        var streamField = route == WebChat ? "" : stream ? "\"stream\":true," : "\"stream\":false,";
        return $$"""{"model":"{{provider}}/vendor/Model",{{streamField}}{{settings}},{{options}}}""";
    }

    private static HttpResponseMessage Audio()
    {
        var content = new ByteArrayContent("audio"u8.ToArray());
        content.Headers.ContentType = new("audio/wav");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, creeksideComputeEuqaiLOVO: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
