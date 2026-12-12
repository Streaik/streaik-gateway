using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;

namespace Streaik.Gateway.Tests;

public sealed class HostedMcpFormTests
{
    private const string Api = "/api/chat", Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses";
    private const string SecretAnswer = "answer-for-mcp-only";
    private const string RequestState = "  keep this opaque\nΩ/\\=  ";

    [Theory]
    [InlineData(Api, true)]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    public async Task Multiple_forms_and_rounds_resume_before_inference(string path, bool stream)
    {
        var function = HostedToolTurn.McpFunctionName("", "inventory", "lookup");
        var mcpCalls = 0;
        var providerCalls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.DoesNotContain("ai_input_required", request.RawBody);
            Assert.DoesNotContain(SecretAnswer, request.RawBody);
            Assert.DoesNotContain("form_continuation", request.RawBody);
            if (Interlocked.Increment(ref providerCalls) != 1)
            {
                Assert.Equal(3, Volatile.Read(ref mcpCalls));
                Assert.Contains("original-call", request.RawBody);
                Assert.Contains("fixture-tool-completion", request.RawBody);
                return FixtureHost.Reply(request);
            }
            var arguments = "{\"sku\":\"original-item\"}";
            if (request.Path == Chat)
            {
                var tool = new { id = "original-call", type = "function", function = new { name = function, arguments } };
                if (request.Stream)
                    return FixtureHost.Sse(JsonSerializer.Serialize(new { id = "chat_original", model = "test", choices = new[] { new { index = 0,
                        delta = new { tool_calls = new[] { new { index = 0, tool.id, tool.type, tool.function } } }, finish_reason = "tool_calls" } } }), "[DONE]");
                return FixtureHost.Json(JsonSerializer.Serialize(new { id = "chat_original", model = "test", choices = new[] { new { index = 0,
                    message = new { role = "assistant", tool_calls = new[] { tool } }, finish_reason = "tool_calls" } } }));
            }
            if (request.Path == Messages)
            {
                var block = new { type = "tool_use", id = "original-call", name = function, input = new { sku = "original-item" } };
                if (request.Stream) return FixtureHost.Sse(FixtureHost.MessageStart,
                    JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = block }),
                    """{"type":"content_block_stop","index":0}""", """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""", """{"type":"message_stop"}""");
                return FixtureHost.Json(JsonSerializer.Serialize(new { type = "message", id = "msg_original", model = "test", role = "assistant", stop_reason = "tool_use", content = new[] { block } }));
            }
            var response = new { id = "resp_original", @object = "response", model = "test", status = "completed", output = new[] {
                new { type = "function_call", id = "fc_original", call_id = "original-call", name = function, arguments, status = "completed" } } };
            return request.Stream ? FixtureHost.Sse(JsonSerializer.Serialize(new { type = "response.completed", sequence_number = 0, response }))
                : FixtureHost.Json(JsonSerializer.Serialize(response));
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new() {
                AllowUnreviewedResults = true, ToolNames = new HashSet<string> { "lookup" } }),
                CreateMcpHandler: _ => new FormServer(() => Interlocked.Increment(ref mcpCalls))));
        });

        var model = path == Messages ? "anthropic/test" : "openai/test";
        var headers = GatewayTests.ChatHeaders(model[..model.IndexOf('/')], ("x-openai-key", "test-key"), ("x-anthropic-key", "test-key"));
        var request = GatewayTests.Request(path, model, stream);
        const string descriptor = """{"server_label":"inventory","server_url":"https://example.test/mcp","require_approval":"never","capabilities":{"elicitation":{"form":{},"url":{}}}}""";
        var schema = JsonNode.Parse($$"""{"type":"object","mcp":{{descriptor}}}""");
        request["tools"] = new JsonArray(path switch
        {
            Api => new JsonObject { ["name"] = "mcp", ["inputSchema"] = schema },
            Chat => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "mcp", ["parameters"] = schema } },
            Messages => new JsonObject { ["name"] = "mcp", ["input_schema"] = schema },
            _ => JsonNode.Parse(descriptor)!.AsObject().AlsoMcp()
        });

        using var initial = await host.PostAsync(path, request.ToJsonString(), headers);
        var initialWire = await GatewayTests.Success(initial);
        var first = Forms(path, stream, initialWire);
        Assert.True(first.Length == 2, $"Expected two form calls after {mcpCalls} MCP dispatches: {initialWire}");
        using var partial = await host.PostAsync(path, Answer(path, request, first[..1]).ToJsonString(), headers);
        Assert.Equal(HttpStatusCode.Forbidden, partial.StatusCode);
        var followup = Answer(path, request, first);
        var changed = followup.DeepClone().AsObject();
        var original = changed[path == Responses ? "input" : "messages"]![0]!;
        if (path == Api) original["parts"]![0]!["text"] = "altered history";
        else original["content"] = "altered history";
        using var invalid = await host.PostAsync(path, changed.ToJsonString(), headers);
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
        var racing = await Task.WhenAll(host.PostAsync(path, followup.ToJsonString(), headers), host.PostAsync(path, followup.ToJsonString(), headers));
        using var rejected = Assert.Single(racing, response => response.StatusCode == HttpStatusCode.Forbidden);
        using var second = Assert.Single(racing, response => response.IsSuccessStatusCode);
        var next = Forms(path, stream, await GatewayTests.Success(second));
        Assert.Single(next);
        Assert.Equal(1, providerCalls);
        Assert.Equal(2, mcpCalls);
        using var replay = await host.PostAsync(path, followup.ToJsonString(), headers);
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
        using var final = await host.PostAsync(path, Answer(path, request, next, cancel: true).ToJsonString(), headers);
        Assert.Contains("hello", await GatewayTests.Success(final));
        Assert.Equal(2, providerCalls);
        Assert.Equal(3, mcpCalls);
    }

    private static JsonNode[] Forms(string path, bool stream, string payload)
    {
        if (path == Api) return GatewayTests.StreamParts(payload).Where(part => (string?)part["type"] == "tool-input-available" &&
            (string?)part["toolName"] == "ai_input_required").ToArray();
        if (stream)
        {
            var parts = GatewayTests.StreamParts(payload);
            if (path == Responses) return parts.Where(part => (string?)part["type"] == "response.output_item.done").Select(part => part["item"]!).ToArray();
            if (path == Chat) return parts.SelectMany(part => part["choices"]?[0]?["delta"]?["tool_calls"]?.AsArray() ?? []).OfType<JsonNode>().ToArray();
            return parts.Where(part => (string?)part["type"] == "content_block_start").Select(part => part["content_block"]!).ToArray();
        }
        var body = JsonNode.Parse(payload)!;
        return (path == Responses ? body["output"] : path == Chat ? body["choices"]![0]!["message"]!["tool_calls"] : body["content"])!.AsArray().OfType<JsonNode>().ToArray();
    }

    private static JsonObject Answer(string path, JsonObject request, JsonNode[] forms, bool cancel = false)
    {
        var body = request.DeepClone().AsObject();
        if (path == Responses && body["input"] is JsonValue prompt)
            body["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt.DeepClone() });
        var history = body[path == Responses ? "input" : "messages"]!.AsArray();
        var calls = new JsonArray();
        var results = new JsonArray();
        foreach (var (form, index) in forms.Select((form, index) => (form, index)))
        {
            var id = (string?)form[path == Api ? "toolCallId" : path == Responses ? "call_id" : "id"];
            var action = cancel ? "cancel" : index == 1 ? "decline" : "accept";
            var answer = new JsonObject { ["action"] = action };
            if (action == "accept") answer["content"] = new JsonObject { ["value"] = SecretAnswer };
            var copy = form.DeepClone().AsObject();
            copy.Remove("index");
            if (path == Api)
            {
                copy["type"] = "dynamic-tool";
                copy["state"] = "output-available";
                copy["callProviderMetadata"] = copy["providerMetadata"]?.DeepClone();
                copy.Remove("providerMetadata");
                copy["output"] = answer;
            }
            calls.Add(copy);
            if (path == Chat) results.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = answer.ToJsonString() });
            if (path == Messages) results.Add(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = answer.ToJsonString() });
            if (path == Responses) results.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = answer.ToJsonString() });
        }
        if (path == Responses) foreach (var form in calls) history.Add(form!.DeepClone());
        else history.Add(new JsonObject { ["role"] = "assistant", [path == Api ? "parts" : path == Messages ? "content" : "tool_calls"] = calls,
            ["id"] = path == Api ? "assistant-form" : null });
        if (path == Messages) history.Add(new JsonObject { ["role"] = "user", ["content"] = results });
        else foreach (var result in results) history.Add(result!.DeepClone());
        return body;
    }

    private sealed class FormServer(Func<int> nextCall) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is null) return new(HttpStatusCode.NoContent);
            var rpc = JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!;
            var id = rpc["id"]?.ToJsonString();
            if (id is null) return new(HttpStatusCode.Accepted);
            var result = (string?)rpc["method"] switch
            {
                "server/discover" => """{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}""",
                "tools/list" => """{"tools":[{"name":"lookup","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}]}""",
                "tools/call" => Execute(rpc["params"]!),
                _ => throw new InvalidOperationException(rpc.ToJsonString())
            };
            return FixtureHost.Json($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""");
        }

        private string Execute(JsonNode request)
        {
            var elicitation = request["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["elicitation"];
            Assert.IsType<JsonObject>(elicitation?["form"]);
            Assert.Null(elicitation?["url"]);
            Assert.Equal("original-item", (string?)request["arguments"]?["sku"]);
            var round = nextCall();
            if (round > 1)
            {
                Assert.Equal(round == 2 ? RequestState : "", (string?)request["requestState"]);
                var answers = request["inputResponses"]!.AsObject();
                Assert.Equal(round == 2 ? 2 : 1, answers.Count);
                if (round == 2)
                {
                    Assert.Contains(SecretAnswer, answers["a"]!.ToJsonString());
                    Assert.Contains("decline", answers["b"]!.ToJsonString());
                }
                else Assert.Contains("cancel", answers["a"]!.ToJsonString());
            }
            else Assert.Null(request["inputResponses"]);
            if (round == 3) return """{"content":[{"type":"text","text":"fixture-tool-completion"}]}""";
            const string form = """{"method":"elicitation/create","params":{"mode":"form","message":"Review","requestedSchema":{"type":"object","properties":{"value":{"type":"string"}}}}}""";
            var requests = new JsonObject { ["a"] = JsonNode.Parse(form) };
            if (round == 1) requests["b"] = JsonNode.Parse(form);
            return JsonSerializer.Serialize(new { resultType = "input_required", requestState = round == 1 ? RequestState : "", inputRequests = requests });
        }
    }
}

file static class FormDescriptor
{
    internal static JsonObject AlsoMcp(this JsonObject descriptor)
    { descriptor["type"] = "mcp"; descriptor["name"] = "mcp"; return descriptor; }
}
