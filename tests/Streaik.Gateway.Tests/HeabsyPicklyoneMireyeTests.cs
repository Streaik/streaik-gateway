using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.Mireye;

namespace Streaik.Gateway.Tests;

public sealed class HeabsyPicklyoneMireyeTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";
    private const string Nested = """{"values":[null,false,0,{"empty":[]}]}""";
    private const string Final = """
        {"answer":"Flood risk is low.","confidence":"high","fields_used":["flood"],"data_gaps":[],"trace":{"values":[null,false,0,{"empty":[]}]},
         "citations":[{"source_url":"https://example.com/flood","source":"Flood map","field":"flood"}],
         "future":{"empty":{},"status":null,"authorization":"test-mireye"}}
        """;

    [Fact]
    public async Task Discovery_requires_credentials_and_preserves_native_model_ids()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            var provider = request.Host.Split('.')[1];
            Assert.Equal($"Bearer test-{provider}", request.Headers["Authorization"]);
            return FixtureHost.Json("""{"data":[{"id":"vendor/Model","name":"Model name","owned_by":"vendor"},{"id":"old","active":false}]}""");
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var empty = await GatewayTests.Success(anonymous);
        foreach (var id in new[] { "heabsy", "picklyone", "mireye" }) Assert.DoesNotContain($"{id}/", empty);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("heabsy"), Key("picklyone"), Key("mireye"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var (id, name) in new[] { ("heabsy/vendor/Model", "Model name"), ("picklyone/vendor/Model", "Model name"), ("mireye/ask", "Mireye Earth Ask") })
        {
            var model = Assert.Single(models, model => (string?)model!["id"] == id)!;
            Assert.Equal(name, (string?)model["name"]);
            Assert.Equal("language", (string?)model["type"]);
        }
        Assert.DoesNotContain(models, model => (string?)model!["id"] is "heabsy/old" or "picklyone/old");
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("heabsy", Chat, false)]
    [InlineData("heabsy", Chat, true)]
    [InlineData("heabsy", Messages, false)]
    [InlineData("heabsy", Messages, true)]
    [InlineData("heabsy", Responses, false)]
    [InlineData("heabsy", Responses, true)]
    [InlineData("heabsy", WebChat, true)]
    [InlineData("picklyone", Chat, false)]
    [InlineData("picklyone", Chat, true)]
    [InlineData("picklyone", Messages, false)]
    [InlineData("picklyone", Messages, true)]
    [InlineData("picklyone", Responses, false)]
    [InlineData("picklyone", Responses, true)]
    [InlineData("picklyone", WebChat, true)]
    public async Task Compatible_routes_preserve_native_options_and_reply_extensions(string provider, string route, bool stream)
    {
        await using var host = await Start(request => CompatibleReply(request, route == Messages));
        var body = Body(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse("""
            {"future":{"values":[null,false,0,{"empty":[]}]},"model":"ignored","stream":false,"authorization":"ignored","messages":[]}
            """);
        if (route == Chat) body[provider] = options;
        else body[route == Messages ? "providerOptions" : "providerMetadata"] = new JsonObject { [provider] = options };

        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_reply", wire);
        Assert.Contains(Nested, wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal($"api.{provider}.com", sent.Host);
        Assert.Equal(route == Messages ? Messages : Chat, sent.Path);
        Assert.Equal($"Bearer test-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(Nested, sent.Body["future"]!.ToJsonString());
        Assert.NotEmpty(sent.Body["messages"]!.AsArray());
        foreach (var field in new[] { provider, "providerMetadata", "providerOptions", "authorization" }) Assert.Null(sent.Body[field]);
        if (route == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(WebChat, true)]
    public async Task Mireye_uses_native_ask_and_returns_raw_trace_and_citations(string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/ask/stream"
            ? Sse("event: delta\ndata: {\"text\":\"Flood risk \"}\n\nevent: delta\ndata: {\"text\":\"is low.\"}\n\nevent: final\ndata: "
                + JsonNode.Parse(Final)!.ToJsonString() + "\n\n")
            : FixtureHost.Json(Final));
        var body = Body(route, "mireye/ask", stream);
        var options = JsonNode.Parse("""
            {"address":"  1 Main St  ","include_trace":true,"future":{"values":[null,false,0,{"empty":[]}]},
             "question":"ignored","stream":false,"model":"ignored","authorization":"ignored"}
            """);
        body[route == Responses ? "providerOptions" : "providerMetadata"] = new JsonObject { ["mireye"] = options };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("mireye"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Flood risk ", wire);
        Assert.Contains("is low.", wire);
        Assert.Contains("https://example.com/flood", wire);
        Assert.Contains(Nested, wire);
        Assert.DoesNotContain("test-mireye", wire);
        if (route == Chat && !stream)
        {
            var annotation = JsonNode.Parse(wire)!["choices"]![0]!["message"]!["annotations"]![0]!;
            Assert.Equal("https://example.com/flood", (string?)annotation["url_citation"]!["url"]);
        }
        if (route == WebChat)
        {
            Assert.Contains("source-url", wire);
            Assert.Contains("data-mireye.final", wire);
            Assert.Contains("text-delta", wire);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.mireye.com", stream ? "/v1/ask/stream" : "/v1/ask"), (sent.Host, sent.Path));
        Assert.Equal("Bearer test-mireye", sent.Headers["Authorization"]);
        Assert.Equal("hello", (string?)sent.Body!["question"]);
        Assert.Equal("1 Main St", (string?)sent.Body["address"]);
        Assert.Equal(true, (bool?)sent.Body["include_trace"]);
        Assert.Equal(Nested, sent.Body["future"]!.ToJsonString());
        foreach (var field in new[] { "model", "stream", "lat", "lng", "authorization", "providerOptions", "providerMetadata" }) Assert.Null(sent.Body[field]);
    }

    [Fact]
    public async Task Mireye_uses_latest_user_turn_and_normalizes_coordinates_without_enabling_trace()
    {
        await using var host = await Start(_ => FixtureHost.Json(Final));
        using var response = await host.PostAsync(Messages, """
            {"model":"mireye/ask","max_tokens":32,"messages":[{"role":"user","content":"older"},{"role":"assistant","content":"old answer"},
              {"role":"user","content":[{"type":"text","text":"new"},{"type":"text","text":"question"}]}],"mireye":{"lat":"0","lng":-122.4}}
            """, Key("mireye"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("new\nquestion", (string?)sent["question"]);
        Assert.Equal(0d, (double?)sent["lat"]);
        Assert.Equal(-122.4, (double?)sent["lng"]);
        Assert.Equal(false, (bool?)sent["include_trace"]);
        Assert.Null(sent["address"]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"address\":\"1 Main St\",\"lat\":0,\"lng\":0}")]
    [InlineData("{\"lat\":0}")]
    [InlineData("{\"lat\":91,\"lng\":0}")]
    [InlineData("{\"lat\":\"NaN\",\"lng\":0}")]
    [InlineData("{\"address\":\"1 Main St\",\"include_trace\":\"true\"}")]
    public async Task Mireye_rejects_invalid_location_or_trace_before_contacting_upstream(string options)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request."));
        var body = Body(Responses, "mireye/ask", false);
        body["mireye"] = JsonNode.Parse(options);
        using var response = await host.PostAsync(Responses, body.ToJsonString(), Key("mireye"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("event: delta\ndata: {\"text\":\"Partial\"}\n\n", "without its final event")]
    [InlineData("event: error\ndata: {\"error\":\"native error test-mireye\"}\n\n", "native error")]
    public async Task Mireye_requires_an_authoritative_final_frame(string events, string error)
    {
        await using var host = await Start(_ => Sse(events));
        using var response = await host.PostAsync(Responses, """
            {"model":"mireye/ask","stream":true,"input":"hello","mireye":{"lat":0,"lng":0}}
            """, Key("mireye"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.failed", wire);
        Assert.Contains(error, wire);
        Assert.DoesNotContain("response.completed", wire);
        Assert.DoesNotContain("test-mireye", wire);
    }

    [Theory]
    [InlineData("heabsy")]
    [InlineData("picklyone")]
    [InlineData("mireye")]
    public async Task No_legacy_media_stubs_are_exposed(string provider)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request."));
        using var result = await host.PostAsync("/v1/images/generations", $$"""{"model":"{{provider}}/ask","prompt":"draw"}""", Key(provider));
        Assert.False(result.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static JsonObject Body(string route, string model, bool stream)
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        body["model"] = model;
        if (route != WebChat) body["stream"] = stream;
        return body;
    }

    private static HttpResponseMessage CompatibleReply(FixtureHost.UpstreamRequest request, bool messages)
    {
        if (messages)
        {
            var message = $$$"""{"id":"msg_1","type":"message","model":"vendor/Model","role":"assistant","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1},"native_reply":{{{Nested}}}}""";
            if (!request.Stream) return FixtureHost.Json(message);
            return Sse("data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":1}}}\n\n"
                + "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"hello\"}}\n\n"
                + "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n"
                + "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\n"
                + "data: {\"type\":\"message_stop\",\"native_reply\":" + Nested + "}\n\n");
        }
        if (!request.Stream) return FixtureHost.Json($$$"""
            {"id":"chatcmpl_1","object":"chat.completion","model":"vendor/Model","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_reply":{{{Nested}}}}
            """);
        return Sse("data: " + $$$"""
            {"id":"chatcmpl_1","object":"chat.completion.chunk","model":"vendor/Model","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_reply":{{{Nested}}}}
            """ + "\n\ndata: [DONE]\n\n");
    }

    private static HttpResponseMessage Sse(string data) => new(HttpStatusCode.OK) { Content = new StringContent(data, System.Text.Encoding.UTF8, "text/event-stream") };
    private static (string, string) Key(string id) => ($"X-{id}-Key", $"test-{id}");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddHeabsy().AddPicklyone().AddMireye(), additionalHttpClients: ["heabsy", "picklyone", "mireye"]);
}
