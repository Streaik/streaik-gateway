using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.JuiceFactory;
using Streaik.Providers.PaperInstruments;
using Streaik.Providers.Upivia;

namespace Streaik.Gateway.Tests;

public sealed class JuiceFactoryPaperInstrumentsUpiviaTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string PaperModel = "paperinstruments/ultramarine-1-flash";
    private const string Future = """{"null":null,"array":[0,false,{}]}""";
    private static readonly (string, string) Juice = ("X-JuiceFactory-Key", "juice-fixture");
    private static readonly (string, string) Paper = ("X-PaperInstruments-Key", "paper-fixture");
    private static readonly (string, string) Upivia = ("X-Upivia-Key", "upivia-fixture");

    [Fact]
    public async Task Lists_dynamic_and_static_models_without_guessing_an_upstream_endpoint()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.juicefactory.ai", "/v1/models") when r.Headers["Authorization"] == "Bearer " + Juice.Item2
                => FixtureHost.Json("""{"data":[{"id":"vendor/model","type":"language","owned_by":"vendor"}]}"""),
            ("www.upivia.com", "/api/v1/agents") when r.Headers["Authorization"] == "Bearer " + Upivia.Item2
                => FixtureHost.Json("""{"agents":[{"id":"agent-1","name":"Example Agent"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected discovery request: {r.Host}{r.Path}")
        });
        using var response = await host.GetAsync("/v1/models", Juice, Paper, Upivia);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "juicefactory/vendor/model");
        Assert.Contains(models, m => (string?)m?["id"] == PaperModel);
        Assert.Contains(models, m => (string?)m?["id"] == "upivia/agent-1" && (string?)m["name"] == "Example Agent");
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task JuiceFactory_adapts_each_chat_protocol_and_preserves_native_json(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, Request(route, "juicefactory/vendor/model", stream, "juicefactory"), Juice);
        var content = await GatewayTests.Success(response);
        Assert.Contains("hello", content);
        Assert.Contains("future_response", content);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.juicefactory.ai", Chat, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal("Bearer " + Juice.Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["future"]));
        Assert.False(sent.Body.AsObject().ContainsKey("juicefactory"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JuiceFactory_preserves_embeddings_and_sdk_metadata(bool sdk)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","index":0,"embedding":[0.25]}],
            "usage":{"prompt_tokens":2,"total_tokens":2},"native_response":{"unknown":[null,0,false]}}
            """));
        using var response = await host.PostAsync(sdk ? "/api/embeddings" : "/v1/embeddings", sdk
            ? """{"model":"juicefactory/vendor/embed","values":["test"],"providerOptions":{"juicefactory":{"future":null}}}"""
            : """{"model":"juicefactory/vendor/embed","input":"test","juicefactory":{"future":null}}""", Juice);
        var content = await GatewayTests.Success(response);
        Assert.Contains("0.25", content);
        if (sdk) Assert.Contains("native_response", content);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.juicefactory.ai", "/v1/embeddings"), (sent.Host, sent.Path));
        Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
        Assert.True(sent.Body.AsObject().ContainsKey("future"));
        Assert.Null(sent.Body["future"]);
    }

    [Fact]
    public async Task JuiceFactory_keeps_an_explicit_native_tool_choice_over_the_adapter_default()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"juicefactory/vendor/model","input":"hi","tool_choice":{"type":"function","name":"lookup"},
             "tools":[{"type":"function","name":"lookup","parameters":{"type":"object","properties":{}}}],
             "providerOptions":{"juicefactory":{"tool_choice":{"type":"native-choice","options":[null,false]},"model":"wrong","stream":true}}}
            """, Juice);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"native-choice","options":[null,false]}"""), sent.Body!["tool_choice"]));
        Assert.Equal("vendor/model", (string?)sent.Body["model"]);
        Assert.False(sent.Stream);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task PaperInstruments_uses_its_native_endpoints(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, Request(route, PaperModel, stream, "paperinstruments"), Paper,
            ("X-Session-Id", "sticky-session"), ("X-Other-Key", "other-key"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.paperinstruments.com", route == Vercel ? Responses : route, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal("Bearer " + Paper.Item2, sent.Headers["Authorization"]);
        Assert.Equal("sticky-session", sent.Headers["x-session-id"]);
        Assert.False(sent.Headers.ContainsKey("X-Other-Key"));
        if (route == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body!["future"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Upivia_ports_its_session_and_raw_events_on_every_chat_surface(string route, bool stream)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/chat/sessions" => Session,
            "/api/v1/chat/turn" => Turn(),
            _ => throw new InvalidOperationException($"Unexpected Upivia request: {r.Path}")
        });
        using var response = await host.PostAsync(route, Request(route, "upivia/agent-1", stream, "upivia", "\"session\":{\"title\":\"test\"},"), Upivia);
        var result = await GatewayTests.Success(response);
        Assert.Contains("translated", result);
        Assert.Contains("odd-native-event", result);
        Assert.DoesNotContain("private-only", result);
        if (route == Vercel)
            Assert.Contains(GatewayTests.ProviderProgress(result, "upivia"), part => part["event"]?.ToJsonString().Contains("odd-native-event", StringComparison.Ordinal) == true);
        if (route == Responses || route == Messages || route == Vercel) Assert.Contains("lookup", result);
        Assert.Collection(host.Requests,
            r => { Assert.Equal("/api/v1/chat/sessions", r.Path); Assert.Equal("agent-1", (string?)r.Body!["agent_id"]); Assert.Equal("test", (string?)r.Body["title"]); },
            r => { Assert.Equal("/api/v1/chat/turn", r.Path); Assert.Equal("session-1", (string?)r.Body!["sessionId"]); Assert.Equal("hello", (string?)r.Body["message"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), r.Body["future"])); });
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Upivia.Item2, r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upivia_checks_replayed_receipts_without_replaying_the_transcript(bool vercel)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/chat/sessions/session-1" => Session,
            "/api/v1/chat/turn" => Turn(),
            _ => throw new InvalidOperationException($"Unexpected Upivia request: {r.Path}")
        });
        using var response = await host.PostAsync(vercel ? Vercel : Responses, vercel ? """
            {"model":"upivia/agent-1","messages":[{"id":"a","role":"assistant","parts":[{"type":"text","text":"old reply"},
            {"type":"tool-upivia_session","toolCallId":"upivia-session-example","providerExecuted":true,"state":"output-available",
            "output":{"agent_id":"agent-1","sessionId":"session-1"}}]},{"id":"b","role":"user","parts":[{"type":"text","text":"new turn"}]}]}
            """ : """
            {"model":"upivia/agent-1","input":[{"role":"assistant","content":"old reply"},
            {"type":"mcp_call","id":"upivia-session-example","server_label":"upivia","name":"upivia_session","arguments":"{}",
            "output":{"agent_id":"agent-1","sessionId":"session-1"}},{"role":"user","content":"new turn"}]}
            """, Upivia);
        Assert.Contains("translated", await GatewayTests.Success(response));
        Assert.Collection(host.Requests,
            r => { Assert.Equal("/api/v1/chat/sessions/session-1", r.Path); Assert.Null(r.Body); },
            r => { Assert.Equal("new turn", (string?)r.Body!["message"]); Assert.Equal("session-1", (string?)r.Body["sessionId"]); });
    }

    [Fact]
    public async Task Upivia_replays_the_streamed_tool_result_on_a_fresh_gateway()
    {
        JsonObject assistant;
        await using (var first = await Start(r => r.Path switch
        {
            "/api/v1/chat/sessions" => Session,
            "/api/v1/chat/turn" => Turn(),
            _ => throw new InvalidOperationException(r.Path)
        }))
        {
            using var response = await first.PostAsync(Vercel, Request(Vercel, "upivia/agent-1", true, "upivia"), Upivia);
            var wire = await GatewayTests.Success(response);
            GatewayTests.AssertNoCustomDataParts(wire);
            var frames = GatewayTests.StreamParts(wire).ToArray();
            var call = Assert.Single(frames, part => (string?)part["type"] == "tool-input-available" && (string?)part["toolName"] == "upivia_session");
            var id = (string?)call["toolCallId"];
            Assert.False(string.IsNullOrEmpty(id));
            var result = Assert.Single(frames, part => (string?)part["type"] == "tool-output-available" && (string?)part["toolCallId"] == id);
            Assert.True((bool?)result["providerExecuted"]);
            Assert.Equal("session-1", (string?)result["output"]?["sessionId"]);
            Assert.NotNull(result["providerMetadata"]?["upivia"]?["nativeItem"]);
            assistant = new JsonObject
            {
                ["id"] = "assistant", ["role"] = "assistant",
                ["metadata"] = GatewayTests.Part(wire, "finish")["messageMetadata"]?.DeepClone(),
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["type"] = "dynamic-tool", ["toolName"] = "upivia_session", ["toolCallId"] = id,
                    ["providerExecuted"] = true, ["state"] = "output-available", ["input"] = call["input"]?.DeepClone(),
                    // This receipt is replayed from output, even if the client does not carry tool metadata.
                    ["output"] = result["output"]?.DeepClone()
                }, JsonNode.Parse("""{"type":"data-upivia-event","data":{"sessionId":"not-a-receipt"}}"""))
            };
        }

        await using var second = await Start(r => r.Path switch
        {
            "/api/v1/chat/sessions/session-1" => Session,
            "/api/v1/chat/turn" => Turn(),
            _ => throw new InvalidOperationException(r.Path)
        });
        var next = JsonNode.Parse(Request(Vercel, "upivia/agent-1", true, "upivia"))!;
        var messages = next["messages"]!.AsArray();
        messages.Add(assistant);
        messages.Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"new turn"}]}"""));
        using var continued = await second.PostAsync(Vercel, next.ToJsonString(), Upivia);
        Assert.Contains("translated", await GatewayTests.Success(continued));
        Assert.Collection(second.Requests,
            r => Assert.Equal("/api/v1/chat/sessions/session-1", r.Path),
            r => { Assert.Equal("new turn", (string?)r.Body!["message"]); Assert.Equal("session-1", (string?)r.Body["sessionId"]); });
    }

    [Fact]
    public async Task Upivia_does_not_post_a_turn_for_another_agents_session()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"session-1","agent_id":"another-agent"}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"upivia/agent-1","input":"hi","upivia":{"sessionId":"session-1"}}
            """, Upivia);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("/api/v1/chat/sessions/session-1", Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Upivia_can_roundtrip_the_returned_assistant_message(string route)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/chat/sessions" or "/api/v1/chat/sessions/session-1" => Session,
            "/api/v1/chat/turn" => Turn(),
            _ => throw new InvalidOperationException($"Unexpected Upivia request: {r.Path}")
        });
        using var first = await host.PostAsync(route, Request(route, "upivia/agent-1", false, "upivia"), Upivia);
        var firstBody = await Body(first);
        var assistant = route == Chat ? firstBody["choices"]![0]!["message"]!.DeepClone() : new JsonObject
        {
            ["role"] = "assistant", ["content"] = firstBody["content"]!.DeepClone()
        };
        var next = new JsonObject
        {
            ["model"] = "upivia/agent-1", ["max_tokens"] = 64,
            ["messages"] = new JsonArray(assistant, JsonNode.Parse("""{"role":"user","content":"next"}"""))
        };
        using var second = await host.PostAsync(route, next.ToJsonString(), Upivia);
        Assert.Contains("translated", await GatewayTests.Success(second));
        Assert.Equal(4, host.Requests.Count);
        Assert.Equal("/api/v1/chat/sessions/session-1", host.Requests.ElementAt(2).Path);
        Assert.Equal("next", (string?)host.Requests.Last().Body!["message"]);
    }

    [Theory]
    [InlineData(Chat, false, "tool_calls")]
    [InlineData(Chat, true, "tool_calls")]
    [InlineData(Messages, false, "pause_turn")]
    [InlineData(Messages, true, "pause_turn")]
    [InlineData(Vercel, true, "tool-calls")]
    public async Task Upivia_waiting_turns_keep_the_protocol_stop_reason(string route, bool stream, string expected)
    {
        await using var host = await Start(r => r.Path.EndsWith("/sessions", StringComparison.Ordinal) ? Session
            : NamedSse(("tool_pending", """{"approval_id":"approval-1"}"""), ("done", "{}")));
        using var response = await host.PostAsync(route, Request(route, "upivia/agent-1", stream, "upivia"), Upivia);
        Assert.Contains($"\"{expected}\"", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upivia_distinguishes_waiting_for_approval_from_a_disconnected_stream(bool disconnected)
    {
        await using var host = await Start(r => r.Path.EndsWith("/sessions", StringComparison.Ordinal) ? Session
            : disconnected ? NamedSse(("message_delta", """{"delta":"partial"}"""))
            : NamedSse(("local_tools_pending", """{"approval_id":"approval-1"}"""), ("done", """{"status":"approval_required"}""")));
        using var response = await host.PostAsync(Responses, """{"model":"upivia/agent-1","input":"hi","stream":true}""", Upivia);
        var body = await GatewayTests.Success(response);
        Assert.Contains(disconnected ? "error" : "response.incomplete", body);
        Assert.Single(host.Requests, r => r.Path == "/api/v1/chat/turn");
    }

    private static HttpResponseMessage Session => FixtureHost.Json("""{"id":"session-1","agent_id":"agent-1","closed_at":null,"api_key":"private-only"}""");

    private static HttpResponseMessage Turn() => NamedSse(
        ("thinking", """{"delta":"checking"}"""),
        ("tool_planned", """{"tool_name":"lookup","tool_call_id":"call-1","arguments":{"term":"hello"}}"""),
        ("tool_done", """{"tool_name":"lookup","tool_call_id":"call-1","result":{"info":[null,false]}}"""),
        ("odd-native-event", """{"unknown":[null,0,false],"access_token":"private-only"}"""),
        ("message_delta", """{"delta":"translated","sessionId":"session-1"}"""),
        ("done", """{"usage":{"inputTokens":4,"outputTokens":2}}"""));

    private static HttpResponseMessage NamedSse(params (string Name, string Data)[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(frames.Select(f => $"event: {f.Name}\ndata: {f.Data}\n\n")), Encoding.UTF8, "text/event-stream")
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, s => s.AddJuiceFactory().AddPaperInstruments().AddUpivia(),
            additionalHttpClients: ["juicefactory", "paperinstruments", "upivia"]);

    private static string Request(string route, string model, bool stream, string provider, string extra = "")
    {
        var input = route switch
        {
            Responses => "\"input\":\"hello\"",
            Messages => "\"max_tokens\":64,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]",
            Vercel => "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}]",
            _ => "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]"
        };
        var scoped = $"\"{provider}\":{{{extra}\"future\":{Future}}}";
        if (route == Vercel) scoped = $"\"providerMetadata\":{{{scoped}}}";
        return $"{{\"model\":\"{model}\",\"stream\":{(stream ? "true" : "false")},{input},{scoped}}}";
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
