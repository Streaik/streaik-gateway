using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LogitsTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", ApiChat = "/api/chat";
    private const string DeepSeek = "logits/deepseek-v4.1-flash-abliterated", Kimi = "moonshotai/kimi-k3.1-pro";
    private static readonly (string, string) Key = ("x-logits-key", "logits-fixture");

    [Fact]
    public async Task Models_use_the_standard_catalog_and_preserve_upstream_ids()
    {
        await using var host = await Start();
        using var response = await host.GetAsync("/v1/models", Key);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Contains(data, model => (string?)model?["id"] == $"logits/{DeepSeek}");
        Assert.Contains(data, model => (string?)model?["id"] == $"logits/{Kimi}");

        var call = Assert.Single(host.Requests, request => request.Host == "api.logits.com");
        Assert.Equal("GET", call.Method);
        Assert.Equal("/v1/models", call.Path);
        Assert.Equal("Bearer logits-fixture", call.Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(ApiChat, true)]
    public async Task Text_routes_use_the_expected_dialect_and_pass_through_options(string route, bool stream)
    {
        await using var host = await Start();
        var model = route == ApiChat ? Kimi : DeepSeek;
        var input = new JsonObject { ["model"] = $"logits/{model}" };
        if (route != ApiChat) input["stream"] = stream;
        if (route == Responses) input["input"] = "hello";
        else input["messages"] = JsonNode.Parse(route == ApiChat
            ? """[{"id":"user","role":"user","parts":[{"type":"text","text":"hello"}]}]"""
            : """[{"role":"user","content":"hello"}]""");
        if (route == Messages) input["max_tokens"] = 32;
        if (route == Chat)
        {
            input["store"] = false;
            input["reasoning_effort"] = "max";
            if (stream) input["stream_options"] = JsonNode.Parse("""{"include_usage":true}""");
        }
        input[route == ApiChat ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""
            {"logits":{"include_reasoning":true,"model":"ignored","stream":false,"authorization":"ignored"}}
            """);
        using var response = route == Messages
            ? await host.PostAsync(route, input.ToJsonString(), Key, ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"))
            : await host.PostAsync(route, input.ToJsonString(), Key);
        Assert.Contains("hello", await GatewayTests.Success(response));
        if (stream) Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var call = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("api.logits.com", call.Host);
        Assert.Equal(route == ApiChat ? Chat : route, call.Path);
        Assert.Equal("Bearer logits-fixture", call.Headers["Authorization"]);
        Assert.False(call.Headers.ContainsKey(Key.Item1));
        Assert.Equal(stream, call.Stream);
        var body = call.Body!;
        Assert.Equal(model, (string?)body["model"]);
        Assert.Equal(stream, (bool?)body["stream"]);
        Assert.True((bool?)body["include_reasoning"]);
        Assert.Null(body["authorization"]);
        Assert.Null(body["providerOptions"]);
        Assert.Null(body["providerMetadata"]);
        if (route == Chat)
        {
            Assert.False((bool?)body["store"]);
            Assert.Equal("max", (string?)body["reasoning_effort"]);
            if (stream) Assert.True((bool?)body["stream_options"]?["include_usage"]);
        }
        if (route == Messages)
        {
            Assert.Equal("2023-06-01", call.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", call.Headers["anthropic-beta"]);
        }
        if (route == ApiChat)
        {
            Assert.Null(body["temperature"]);
            Assert.Null(body["top_p"]);
        }
    }

    [Fact]
    public async Task Api_chat_replays_native_reasoning_from_the_previous_turn()
    {
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"id":"chat_1","model":"upstream-revision","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"prior thought"}}]}""",
            """{"id":"chat_1","model":"upstream-revision","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""", "[DONE]"));
        var input = GatewayTests.Request(ApiChat, $"logits/{Kimi}", true);
        using var first = await host.PostAsync(ApiChat, input.ToJsonString(), Key);
        var events = (await GatewayTests.Success(first)).Split('\n')
            .Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!);
        var end = Assert.Single(events, part => (string?)part["type"] == "reasoning-end");
        Assert.NotNull(end["providerMetadata"]?["logits"]);

        var assistant = JsonNode.Parse("""
            {"id":"assistant","role":"assistant","parts":[{"type":"reasoning","text":"prior thought"},{"type":"text","text":"hello"}]}
            """)!;
        assistant["parts"]![0]!["providerMetadata"] = end["providerMetadata"]!.DeepClone();
        input["messages"]!.AsArray().Add(assistant);
        input["messages"]!.AsArray().Add(JsonNode.Parse("""
            {"id":"next","role":"user","parts":[{"type":"text","text":"continue"}]}
            """));
        using var second = await host.PostAsync(ApiChat, input.ToJsonString(), Key);
        await GatewayTests.Success(second);

        var history = host.Requests.Last().Body!["messages"]!.AsArray();
        var previous = Assert.Single(history, message => (string?)message?["role"] == "assistant");
        Assert.Equal("prior thought", (string?)previous!["reasoning_content"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? upstream = null) => FixtureHost.StartAsync(
        upstream ?? (request => (request.Host, request.Path) == ("api.logits.com", "/v1/models")
            ? FixtureHost.Json($$"""{"data":[{"id":"{{DeepSeek}}"},{"id":"{{Kimi}}"}]}""")
            : FixtureHost.Reply(request)),
        services => services.AddLogits(), additionalHttpClients: ["logits"]);
}
