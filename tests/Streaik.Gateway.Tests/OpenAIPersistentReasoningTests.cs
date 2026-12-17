using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class OpenAIPersistentReasoningTests
{
    private const string Model = "openai/fixture";
    private const string Native = "/v1/responses", Chat = "/api/chat";
    private static readonly (string, string) Key = ("X-OpenAI-Key", "fixture-key");
    private const string Reasoning = """{"experimental":{"persistent":{"deadline":"24h"}}}""";
    private const string State = """
        [
          {"type":"reasoning_deadline","id":"rd_1","deadline":"2026-12-08T14:00:00Z","reason":"activated"},
          {"type":"current_time_reminder","id":"ctr_1","current_time":"2026-12-07T14:00:00Z"},
          {"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"opaque-state"},
          {"type":"clock_call","id":"cc_1","call_id":"clock_1"},
          {"type":"clock_call_output","id":"cco_1","call_id":"clock_1","output":"2026-12-07T14:20:00Z"},
          {"type":"function_call","id":"fc_1","call_id":"call_lookup","name":"lookup","arguments":"{}","status":"completed"}
        ]
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Api_chat_replays_tool_only_turn_without_renewing_deadline(bool doneItemsOnly)
    {
        var request = GatewayTests.Request(Chat, Model, stream: true);
        request["reasoning"] = "high"; // A generic composer setting must not override Persistent.
        request["providerMetadata"] = JsonNode.Parse($$$"""{"openai":{"reasoning":{{{Reasoning}}},"tools":[{"type":"clock"}]}}""");
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"}}]""");
        var prior = JsonNode.Parse(State)!.AsArray();
        IEnumerable<string> events = doneItemsOnly ? prior.Select((item, index) => new JsonObject
        {
            ["type"] = "response.output_item.done", ["output_index"] = index, ["item"] = item!.DeepClone()
        }.ToJsonString()) : [];
        var terminal = Terminal(doneItemsOnly ? [] : prior);
        JsonNode metadata;
        await using (var first = await FixtureHost.StartAsync(_ => FixtureHost.Sse([.. events, terminal])))
        {
            using var response = await first.PostAsync(Chat, request.ToJsonString(), Key);
            var wire = await GatewayTests.Success(response);
            var call = GatewayTests.Part(wire, "tool-input-available");
            Assert.Equal("lookup", (string?)call["toolName"]);
            Assert.DoesNotContain("\"toolName\":\"clock\"", wire);
            metadata = GatewayTests.Part(wire, "reasoning-end")["providerMetadata"]!.DeepClone();
            Assert.Equal(prior.Select(item => (string?)item!["id"]), metadata["openai"]!["responsesReplay"]!["items"]!.AsArray().Select(item => (string?)item!["id"]));
            CheckRequest(Assert.Single(first.Requests).Body!);
        }

        // A client must not be able to turn replay metadata into a new deadline update on API Chat.
        metadata["openai"]!["responsesReplay"]!["items"]!.AsArray().Add(JsonNode.Parse($$"""{"type":"configuration_update","reasoning":{{Reasoning}}}"""));
        request["messages"]!.AsArray().Add(new JsonObject
        {
            ["role"] = "assistant", ["id"] = "saved-reply", ["parts"] = new JsonArray(
                new JsonObject { ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = metadata },
                JsonNode.Parse("""{"type":"dynamic-tool","toolName":"lookup","toolCallId":"call_lookup","state":"output-available","input":{},"output":"Found it","approval":{"id":"call_lookup","approved":true}}"""))
        });
        await using var fresh = await FixtureHost.StartAsync(_ => FixtureHost.Sse(Terminal([], "reasoning_deadline_exceeded")));
        using var resumed = await fresh.PostAsync(Chat, request.ToJsonString(), Key);
        var finish = GatewayTests.Part(await GatewayTests.Success(resumed), "finish");
        Assert.Equal("other", (string?)finish["finishReason"]);
        Assert.Equal("reasoning_deadline_exceeded", (string?)finish["messageMetadata"]?["providerMetadata"]?["openai"]?["metadata"]?["incomplete_details"]?["reason"]);
        var continuation = Assert.Single(fresh.Requests).Body!;
        CheckRequest(continuation);
        var input = continuation["input"]!.AsArray().Skip(1).ToArray();
        Assert.Equal(prior.Select(item => (string?)item!["type"]).Append("function_call_output"), input.Select(item => (string?)item!["type"]));
        Assert.Equal("opaque-state", (string?)input[2]!["encrypted_content"]);
        Assert.Equal("2026-12-07T14:20:00Z", (string?)input[4]!["output"]);
        Assert.Equal("fc_1", (string?)input[5]!["id"]);
        Assert.Equal("call_lookup", (string?)input[^1]!["call_id"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_responses_forward_explicit_updates_and_incomplete_details(bool stream)
    {
        var request = GatewayTests.Request(Native, Model, stream);
        request["background"] = false;
        request["store"] = false;
        request["include"] = new JsonArray("reasoning.encrypted_content");
        request["reasoning"] = JsonNode.Parse(Reasoning);
        request["tools"] = JsonNode.Parse("""[{"type":"clock"}]""");
        var history = JsonNode.Parse(State)!.AsArray();
        history.Insert(2, JsonNode.Parse("""{"type":"message","role":"assistant","id":"msg_note","phase":"commentary","content":[{"type":"output_text","text":"Working","annotations":[]}]}"""));
        history.Add(JsonNode.Parse("""{"type":"function_call_output","call_id":"call_lookup","output":"Found it"}"""));
        history.Add(JsonNode.Parse($$"""{"type":"configuration_update","reasoning":{{Reasoning}}}"""));
        request["input"] = history;
        var output = JsonNode.Parse(State)!.AsArray();
        var terminal = Terminal(output, "reasoning_deadline_exceeded");
        await using var host = await FixtureHost.StartAsync(_ => stream ? FixtureHost.Sse(terminal) : FixtureHost.Json(JsonNode.Parse(terminal)!["response"]!.ToJsonString()));
        using var response = await host.PostAsync(Native, request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        var result = stream ? GatewayTests.Part(wire, "response.incomplete")["response"]! : JsonNode.Parse(wire)!;
        Assert.True(JsonNode.DeepEquals(output, result["output"]));
        Assert.Equal("reasoning_deadline_exceeded", (string?)result["incomplete_details"]?["reason"]);
        var upstream = Assert.Single(host.Requests).Body!;
        CheckRequest(upstream);
        Assert.True(JsonNode.DeepEquals(history, upstream["input"]));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Native)]
    public async Task Unsupported_models_are_rejected_by_the_upstream_not_the_gateway(string route)
    {
        const string error = "Persistent reasoning is unavailable for this model.";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$$"""{"error":{"message":"{{{error}}}","type":"invalid_request_error","param":"reasoning.experimental.persistent","code":"unsupported_value"}}""", HttpStatusCode.BadRequest));
        var request = GatewayTests.Request(route, Model, stream: true);
        var settings = JsonNode.Parse($$"""{"reasoning":{{Reasoning}},"tools":[{"type":"clock"}]}""")!;
        if (route == Chat) request["providerMetadata"] = new JsonObject { ["openai"] = settings };
        else foreach (var (key, value) in settings.AsObject()) request[key] = value?.DeepClone();
        using var response = await host.PostAsync(route, request.ToJsonString(), Key);
        Assert.Contains(error, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static void CheckRequest(JsonNode request)
    {
        Assert.False((bool?)request["store"]);
        Assert.False((bool?)request["background"]);
        Assert.Null(request["previous_response_id"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Reasoning), request["reasoning"]));
        Assert.Contains(request["tools"]!.AsArray(), tool => (string?)tool!["type"] == "clock");
        Assert.Contains(request["include"]!.AsArray(), include => (string?)include == "reasoning.encrypted_content");
    }

    private static string Terminal(JsonArray output, string? incomplete = null) => new JsonObject
    {
        ["type"] = incomplete is null ? "response.completed" : "response.incomplete",
        ["response"] = new JsonObject
        {
            ["id"] = "resp_fixture", ["model"] = "fixture", ["status"] = incomplete is null ? "completed" : "incomplete",
            ["output"] = output.DeepClone(), ["incomplete_details"] = incomplete is null ? null : new JsonObject { ["reason"] = incomplete }
        }
    }.ToJsonString();
}
