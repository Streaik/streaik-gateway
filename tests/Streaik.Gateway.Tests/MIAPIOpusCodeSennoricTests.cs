using System.Text.Json.Nodes;
using Streaik.Providers.MIAPI;
using Streaik.Providers.OpusCode;
using Streaik.Providers.Sennoric;

namespace Streaik.Gateway.Tests;

public sealed class MIAPIOpusCodeSennoricTests
{
    private const string MIAPI = "miapi", OpusCode = "opuscode", Sennoric = "sennoric";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Raw = "[null,false,9007199254740993,{\"nested\":[0,\"\"]}]";

    [Fact]
    public async Task Discovery_uses_the_static_MIAPI_catalog_and_the_two_native_catalogs()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("claude.opuscode.pro", "/api/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/Claude","display_name":"Claude display"},{"id":"old","active":false}]}
                """),
            ("api.sennoric.com", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"fresco","owned_by":"Sennoric","context_length":8192}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(anonymous))!["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key(MIAPI), Key(OpusCode), Key(Sennoric));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!);
        Assert.Equal(3, models.Count);
        Assert.All(models.Values, model => Assert.Equal("language", (string?)model!["type"]));
        Assert.Equal("MIAPI", (string?)models["miapi/miapi-grounded"]!["owned_by"]);
        Assert.Equal("Claude display", (string?)models["opuscode/vendor/Claude"]!["name"]);
        Assert.Equal("Sennoric", (string?)models["sennoric/fresco"]!["owned_by"]);
        Assert.Equal(8192, (int?)models["sennoric/fresco"]!["context_window"]);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    public static IEnumerable<object[]> TextRoutes()
    {
        foreach (var provider in new[] { MIAPI, OpusCode, Sennoric })
        foreach (var route in new[] { Chat, Messages, Responses, Vercel })
        foreach (var stream in route == Vercel ? new[] { true } : new[] { false, true })
            yield return [provider, route, stream];
    }

    [Theory]
    [MemberData(nameof(TextRoutes))]
    public async Task Text_routes_preserve_the_native_protocol_and_raw_scoped_data(string provider, string route, bool stream)
    {
        var nativeModel = provider == MIAPI ? "miapi-grounded" : "vendor/Model";
        await using var host = await Start(request => provider == OpusCode ? ReplyMessages(request.Stream) : ReplyChat(request.Stream));
        var request = GatewayTests.Request(route, $"{provider}/{nativeModel}", stream);
        if (provider == OpusCode)
            request[route switch { Chat => "max_completion_tokens", Responses => "max_output_tokens", Vercel => "maxOutputTokens", _ => "max_tokens" }] = 120;
        if (provider == MIAPI && route == Chat)
            request["messages"]![0]!["content"] = JsonNode.Parse("""[{"type":"text","text":"hel"},{"type":"text","text":"lo"}]""");

        var options = JsonNode.Parse($$"""{"native_option":{{Raw}},"model":"wrong","stream":false,"authorization":"wrong"}""");
        var envelope = route == Vercel ? "providerMetadata" : "providerOptions";
        request[envelope] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["ignored"] = true } };
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Vercel)
        {
            var finish = GatewayTests.Part(wire, "finish");
            Assert.Contains(Raw, finish["messageMetadata"]!["providerMetadata"]![provider]!.ToJsonString());
        }
        else Assert.Contains(Raw, wire);

        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider switch
        {
            MIAPI => ("api.miapi.uk", Chat),
            OpusCode => ("claude.opuscode.pro", "/api" + Messages),
            _ => ("api.sennoric.com", Chat)
        }, (sent.Host, sent.Path));
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(nativeModel, (string?)sent.Body!["model"]);
        Assert.Equal(Raw, sent.Body["native_option"]!.ToJsonString());
        foreach (var field in new[] { envelope, provider, "other", "authorization" }) Assert.Null(sent.Body[field]);
        if (provider == MIAPI) Assert.Equal("hello", (string?)sent.Body["messages"]![0]!["content"]);
        if (provider == OpusCode) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task OpusCode_native_Messages_keeps_tools_headers_and_extension_fields()
    {
        await using var host = await Start(_ => ReplyMessages(false));
        using var response = await host.PostAsync(Messages, $$$$"""
            {"model":"opuscode/vendor/Model","messages":[{"role":"user","content":"hello"}],"max_tokens":120,
             "tools":[{"name":"lookup","input_schema":{"type":"object"}}],"native_context":{{{{Raw}}}}}
            """, Key(OpusCode), ("anthropic-version", "2025-01-01"), ("anthropic-beta", "fixture-beta"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(Raw, body["content"]![0]!["native_trace"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("2025-01-01", sent.Headers["anthropic-version"]);
        Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        Assert.Equal("lookup", (string?)sent.Body!["tools"]![0]!["name"]);
        Assert.Equal(Raw, sent.Body["native_context"]!.ToJsonString());
    }

    [Fact]
    public async Task OpusCode_Vercel_replays_the_native_reasoning_block_without_server_state()
    {
        const string model = "opuscode/vendor/Model";
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"type":"message_start","message":{"id":"msg_1","type":"message","model":"vendor/Model","role":"assistant","content":[]}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"a thought"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"opaque-upstream-signature"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
            """{"type":"message_stop"}"""));
        var first = GatewayTests.Request(Vercel, model, true);
        first["maxOutputTokens"] = 120;
        using var response = await host.PostAsync(Vercel, first.ToJsonString(), Key(OpusCode));
        var metadata = GatewayTests.Part(await GatewayTests.Success(response), "reasoning-end")["providerMetadata"]!.DeepClone();

        // A separate gateway receives only the conversation and the returned metadata.
        await using var next = await Start(request => ReplyMessages(request.Stream));
        var messages = first["messages"]!.AsArray();
        messages.Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "reasoning", ["text"] = "a thought", ["providerMetadata"] = metadata }) });
        messages.Add(JsonNode.Parse("""{"id":"user_2","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var replay = await next.PostAsync(Vercel, first.ToJsonString(), Key(OpusCode));
        Assert.Contains("hello", await GatewayTests.Success(replay));
        var restored = Assert.Single(next.Requests).Body!["messages"]![1]!["content"]![0]!;
        Assert.Equal("thinking", (string?)restored["type"]);
        Assert.Equal("a thought", (string?)restored["thinking"]);
        Assert.Equal("opaque-upstream-signature", (string?)restored["signature"]);
    }

    [Fact]
    public async Task MIAPI_native_Chat_keeps_grounding_extensions_on_the_wire()
    {
        await using var host = await Start(_ => ReplyChat(false));
        using var response = await host.PostAsync(Chat, """
            {"model":"miapi/miapi-grounded","messages":[{"role":"user","content":"hello"}],"knowledge_mode":true}
            """, Key(MIAPI));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(Raw, body["citations"]!.ToJsonString());
        Assert.True((bool?)Assert.Single(host.Requests).Body!["knowledge_mode"]);
    }

    private static HttpResponseMessage ReplyChat(bool stream) => stream ? FixtureHost.Sse($$"""
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"upstream-revision","choices":[{"index":0,"delta":{"content":"hello","future_delta":{{Raw}}},"finish_reason":"stop"}],"citations":{{Raw}}}
        """, "[DONE]") : FixtureHost.Json($$"""
        {"id":"chat_1","object":"chat.completion","created":1,"model":"upstream-revision","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"citations":{{Raw}}}
        """);

    private static HttpResponseMessage ReplyMessages(bool stream) => stream ? FixtureHost.Sse(
        """{"type":"message_start","message":{"id":"msg_1","type":"message","model":"upstream-revision","role":"assistant","content":[],"usage":{"input_tokens":2,"output_tokens":0}}}""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
        $$$$"""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello","native_trace":{{{{Raw}}}}}}""",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
        """{"type":"message_stop"}""") : FixtureHost.Json($$$$"""
        {"id":"msg_1","type":"message","model":"upstream-revision","role":"assistant","content":[{"type":"text","text":"hello","native_trace":{{{{Raw}}}}}],"stop_reason":"end_turn","usage":{"input_tokens":2,"output_tokens":1}}
        """);

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddMIAPI().AddOpusCode().AddSennoric(),
            additionalHttpClients: [MIAPI, OpusCode, Sennoric]);
}
