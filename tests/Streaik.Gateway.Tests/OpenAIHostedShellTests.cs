using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class OpenAIHostedShellTests
{
    private const string Chat = "/api/chat";
    private static readonly (string, string) Key = ("X-OpenAI-Key", "fixture-key");
    private const string Commentary = """{"type":"message","id":"msg_before","role":"assistant","phase":"commentary","content":[{"type":"output_text","text":"Reading the skill.","annotations":[]}]}""";
    private const string Answer = """{"type":"message","id":"msg_after","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"Here is the answer.","annotations":[]}]}""";
    private const string Call = """{"type":"shell_call","id":"sh_fixture","call_id":"call_fixture","status":"completed","action":{"commands":["cat example/SKILL.md"],"timeout_ms":1000},"environment":{"type":"container_reference","container_id":"cntr_fixture"},"agent":{"agent_name":"/root"},"future_call_field":true}""";
    private const string Output = """{"type":"shell_call_output","id":"sho_fixture","call_id":"call_fixture","status":"completed","output":[{"stdout":"skill text\n","stderr":"","outcome":{"type":"exit","exit_code":0}}],"agent":{"agent_name":"/root"},"future_output_field":7}""";
    private const string Available = "tool-input-available";
    private const string Result = "tool-output-available";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shell_card_streams_between_text_parts_and_replays_on_a_fresh_gateway(bool multiAgent)
    {
        var request = Request(multiAgent);
        JsonNode[] frames;
        const string fileList = "/v1/containers/cntr_fixture/files?limit=100&order=desc";
        await using (var first = await FixtureHost.StartAsync(upstream => upstream.Path == fileList
            ? FixtureHost.Json("""{"data":[],"has_more":false}""") : Stream()))
        {
            frames = Frames(await Post(first, request));
            Assert.Equal(["/v1/responses", fileList], first.Requests.Select(upstream => upstream.Path));
            var sent = first.Requests.First();
            Assert.True(JsonNode.DeepEquals(request["providerMetadata"]!["openai"]!["tools"]![0], sent.Body!["tools"]![0]));
        }

        var start = Assert.Single(frames, part => Is(part, "tool-input-start"));
        var input = Assert.Single(frames, part => Is(part, Available));
        var previews = frames.Where(part => Is(part, Result) && (bool?)part["preliminary"] == true).ToArray();
        Assert.Equal(2, previews.Length);
        var result = Assert.Single(frames, part => Is(part, Result) && (bool?)part["preliminary"] != true);
        var deltas = frames.Where(part => Is(part, "tool-input-delta")).ToArray();
        Assert.NotEmpty(deltas);
        Assert.Contains("cat example/SKILL.md", string.Concat(deltas.Select(part => (string?)part["inputTextDelta"])));
        Assert.All(deltas.Concat([start, input, .. previews, result]), part => Assert.Equal("call_fixture", (string?)part["toolCallId"]));
        Assert.All(new[] { start, input, result }.Concat(previews), part =>
        {
            Assert.True((bool?)part["providerExecuted"]);
            Assert.True((bool?)part["dynamic"]);
        });
        Assert.Equal("shell", (string?)input["toolName"]);
        Assert.Equal("cat example/SKILL.md", (string?)input["input"]!["commands"]![0]);
        Assert.Equal("skill text", (string?)previews[0]["output"]!["output"]![0]!["stdout"]);
        Assert.Equal("skill text\n", (string?)previews[1]["output"]!["output"]![0]!["stdout"]);
        Assert.All(previews, part => Assert.Null(part["providerMetadata"]));
        Assert.Equal("skill text\n", (string?)result["output"]!["output"]![0]!["stdout"]);
        Assert.Equal(0, (int?)result["output"]!["output"]![0]!["outcome"]!["exit_code"]);
        Assert.False((bool?)result["output"]!["isError"]);
        Assert.DoesNotContain(frames, part => Is(part, "tool-approval-request"));
        var before = Assert.Single(frames, part => Is(part, "text-delta") && (string?)part["id"] == "msg_before/0");
        var after = Assert.Single(frames, part => Is(part, "text-delta") && (string?)part["id"] == "msg_after/0");
        Assert.Equal("stop", (string?)Assert.Single(frames, part => Is(part, "finish"))["finishReason"]);
        var order = new[] { before, start, input, previews[0], previews[1], result, after }.Select(frame => Array.IndexOf(frames, frame)).ToArray();
        Assert.Equal(order.Order().ToArray(), order);

        var card = Save(input, result);
        card["input"] = new JsonObject { ["commands"] = new JsonArray("display only") };
        var history = History(request, TextPart(frames, before), card, card.DeepClone(), TextPart(frames, after));
        history.Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        await using var fresh = await FixtureHost.StartAsync();
        await Post(fresh, request);
        var replay = Assert.Single(fresh.Requests).Body!;
        Assert.False((bool?)replay["store"]);
        Assert.Null(replay["previous_response_id"]);
        var items = replay["input"]!.AsArray();
        Assert.Equal(new[] { "message", "message", "shell_call", "shell_call_output", "message", "message" }, items.Select(part => (string?)part!["type"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Call), items[2]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Output), items[3]));
        Assert.True(JsonNode.DeepEquals(request["providerMetadata"]!["openai"]!["tools"]![0], replay["tools"]![0]));
    }

    [Theory]
    [InlineData("""{"type":"exit","exit_code":3}""")]
    [InlineData("""{"type":"timeout"}""")]
    public async Task Terminal_only_shell_keeps_failed_command_output_and_coexists_with_client_approvals(string outcome)
    {
        var result = Output.Replace("""{"type":"exit","exit_code":0}""", outcome);
        const string client = """{"type":"function_call","id":"fc_client","call_id":"call_client","status":"completed","name":"lookup","arguments":"{}"}""";
        var request = Request();
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"}}]""");
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(End(Call, result, client, Answer)));
        var frames = Frames(await Post(host, request));
        var shell = Assert.Single(frames, part => Is(part, Available) && (bool?)part["providerExecuted"] == true);
        var output = Assert.Single(frames, part => Is(part, Result));
        Assert.Equal((string?)shell["toolCallId"], (string?)output["toolCallId"]);
        Assert.True((bool?)output["output"]!["isError"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(outcome), output["output"]!["output"]![0]!["outcome"]));
        Assert.Equal("call_client", (string?)Assert.Single(frames, part => Is(part, "tool-approval-request"))["toolCallId"]);
        Assert.Equal("tool-calls", (string?)Assert.Single(frames, part => Is(part, "finish"))["finishReason"]);
    }

    [Fact]
    public async Task Interleaved_calls_keep_their_own_output_and_an_unfinished_call_is_not_successful()
    {
        var second = Call.Replace("sh_fixture", "sh_second").Replace("call_fixture", "call_second")
            .Replace("\"cat example/SKILL.md\"", "\"second command\",\"next command\"");
        var secondAdded = AddedCall.Replace("sh_fixture", "sh_second").Replace("call_fixture", "call_second");
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            Item("added", 0, AddedCall), Item("added", 1, secondAdded),
            """{"type":"response.shell_call_command.delta","output_index":1,"command_index":0,"delta":"second command"}""",
            """{"type":"response.shell_call_command.delta","output_index":1,"command_index":1,"delta":"next command"}""",
            """{"type":"response.shell_call_command.delta","output_index":0,"command_index":0,"delta":"first command"}""",
            Item("done", 0, Call), Item("added", 2, AddedOutput), Item("done", 2, Output),
            """{"type":"response.shell_call_command.done","output_index":1,"command_index":0,"command":"second command"}""",
            Item("done", 1, second), End(Call, second, Output, Answer)));
        var frames = Frames(await Post(host, Request()));
        var deltas = frames.Where(part => Is(part, "tool-input-delta") && (string?)part["toolCallId"] == "call_second");
        Assert.Contains("\"second command\",\"next command", string.Concat(deltas.Select(part => (string?)part["inputTextDelta"])));
        var results = frames.Where(part => Is(part, Result)).ToArray();
        Assert.Equal(new[] { "call_fixture", "call_second" }, results.Select(part => (string?)part["toolCallId"]));
        Assert.False((bool?)results[0]["output"]!["isError"]);
        Assert.True((bool?)results[1]["output"]!["isError"]);
        Assert.Equal("incomplete", (string?)results[1]["output"]!["status"]);
        Assert.Null(results[1]["providerMetadata"]);
    }

    [Fact]
    public async Task Command_boundaries_publish_small_buffered_output_for_the_correct_call()
    {
        const string otherCall = """
            {"type":"shell_call","id":"sh_other","call_id":"call_other","status":"completed","action":{"commands":["printf one","printf two"]},"environment":{"type":"container_reference","container_id":"cntr_fixture"}}
            """;
        const string otherAddedOutput = """{"type":"shell_call_output","id":"sho_other","call_id":"call_other","status":"in_progress","output":[]}""";
        const string otherOutput = """
            {"type":"shell_call_output","id":"sho_other","call_id":"call_other","status":"completed","output":[{"stdout":"one","stderr":"","outcome":{"type":"exit","exit_code":0}},{"stdout":"two","stderr":"","outcome":{"type":"exit","exit_code":0}}]}
            """;
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            Item("done", 0, Call), Item("done", 1, otherCall), Item("added", 2, AddedOutput), Item("added", 3, otherAddedOutput),
            """{"type":"response.shell_call_output_content.delta","item_id":"sho_other","command_index":1,"delta":{"stdout":"t"}}""",
            """{"type":"response.shell_call_output_content.delta","output_index":2,"command_index":0,"delta":{"stdout":"skill text"}}""",
            """{"type":"response.shell_call_output_content.delta","item_id":"sho_other","command_index":1,"delta":{"stdout":"wo"}}""",
            """{"type":"response.shell_call_output_content.done","item_id":"sho_other","command_index":1,"output":[{"stdout":"two","stderr":"","outcome":{"type":"exit","exit_code":0}}]}""",
            """{"type":"response.shell_call_output_content.done","item_id":"sho_other","command_index":0,"output":[{"stdout":"one","stderr":"","outcome":{"type":"exit","exit_code":0}}]}""",
            Item("done", 3, otherOutput), Item("done", 2, Output), End(Call, otherCall, Output, otherOutput)));
        var frames = Frames(await Post(host, Request()));
        var results = frames.Where(part => Is(part, Result)).ToArray();
        var other = results.Where(part => (string?)part["toolCallId"] == "call_other").ToArray();
        Assert.Equal(4, other.Length);
        Assert.Equal("t", (string?)other[0]["output"]!["output"]![0]!["stdout"]);
        Assert.Equal("two", (string?)other[1]["output"]!["output"]![0]!["stdout"]);
        var commands = other[2]["output"]!["output"]!.AsArray();
        Assert.Equal(new[] { 0, 1 }, commands.Select(item => (int)item!["commandIndex"]!));
        Assert.Equal(new[] { "one", "two" }, commands.Select(item => (string?)item!["stdout"]));
        Assert.All(other[..3], part => Assert.True((bool?)part["preliminary"]));
        Assert.NotEqual(true, (bool?)other[3]["preliminary"]);
        var first = Assert.Single(results, part => (string?)part["toolCallId"] == "call_fixture" && (bool?)part["preliminary"] == true);
        Assert.Equal("skill text", (string?)first["output"]!["output"]![0]!["stdout"]);
    }

    [Fact]
    public async Task Local_or_unpaired_shell_items_are_not_projected_and_mismatched_history_is_not_replayed()
    {
        var local = Call.Replace("""{"type":"container_reference","container_id":"cntr_fixture"}""", """{"type":"local"}""");
        await using (var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(Item("added", 0, local), End(local, Output, Answer))))
        {
            var frames = Frames(await Post(host, Request()));
            Assert.DoesNotContain(frames, part => part["toolCallId"] is not null);
        }

        var request = Request();
        var card = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "shell", ["toolCallId"] = "call_fixture",
            ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = new JsonObject(),
            ["callProviderMetadata"] = Metadata(Call), ["resultProviderMetadata"] = Metadata(Output.Replace("call_fixture", "call_other")) };
        var localHistory = card.DeepClone();
        localHistory["callProviderMetadata"] = Metadata(local);
        localHistory["resultProviderMetadata"] = Metadata(Output);
        History(request, card, localHistory);
        await using var fresh = await FixtureHost.StartAsync();
        await Post(fresh, request);
        Assert.All(Assert.Single(fresh.Requests).Body!["input"]!.AsArray(), part => Assert.Equal("message", (string?)part!["type"]));
    }

    [Fact]
    public async Task Native_Responses_route_still_carries_native_shell_events()
    {
        await using var host = await FixtureHost.StartAsync(_ => Stream());
        using var response = await host.PostAsync("/v1/responses", """{"model":"openai/test","input":"Read a skill","stream":true}""", Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.shell_call_command.delta", wire);
        Assert.Contains("response.shell_call_output_content.delta", wire);
        Assert.Contains("response.completed", wire);
        Assert.DoesNotContain("tool-input-available", wire);
    }

    private const string AddedCall = """{"type":"shell_call","id":"sh_fixture","call_id":"call_fixture","status":"in_progress","action":{"commands":[]},"environment":{"type":"container_reference","container_id":"cntr_fixture"}}""";
    private const string AddedOutput = """{"type":"shell_call_output","id":"sho_fixture","call_id":"call_fixture","status":"in_progress","output":[]}""";

    private static HttpResponseMessage Stream() => FixtureHost.Sse(
        """{"type":"response.output_text.delta","item_id":"msg_before","content_index":0,"output_index":0,"delta":"Reading the skill."}""",
        Item("added", 1, AddedCall),
        """{"type":"response.shell_call_command.added","output_index":1,"command_index":0,"command":""}""",
        """{"type":"response.shell_call_command.delta","output_index":1,"command_index":0,"delta":"cat "}""",
        """{"type":"response.shell_call_command.delta","output_index":1,"command_index":0,"delta":"example/SKILL.md"}""",
        """{"type":"response.shell_call_command.done","output_index":1,"command_index":0,"command":"cat example/SKILL.md"}""",
        Item("done", 1, Call), Item("added", 2, AddedOutput),
        """{"type":"response.shell_call_output_content.delta","output_index":2,"command_index":0,"item_id":"sho_fixture","delta":{"stdout":"skill text"}}""",
        """{"type":"response.shell_call_output_content.done","output_index":2,"command_index":0,"item_id":"sho_fixture","output":[{"stdout":"skill text\n","stderr":"","outcome":{"type":"exit","exit_code":0}}]}""",
        Item("done", 2, Output),
        """{"type":"response.output_text.delta","item_id":"msg_after","content_index":0,"output_index":3,"delta":"Here is the answer."}""",
        End(Commentary, Call, Output, Answer));

    private static string Item(string evt, int index, string item) => $$"""{"type":"response.output_item.{{evt}}","output_index":{{index}},"item":{{item}}}""";
    private static string End(params string[] output) => $$$"""{"type":"response.completed","response":{"id":"resp_fixture","model":"test","status":"completed","created_at":1,"output":[{{{string.Join(',', output)}}}]}}""";
    private static JsonObject Request(bool multiAgent = false)
    {
        var request = JsonNode.Parse("""
            {"model":"openai/test","providerMetadata":{"openai":{"tools":[{"type":"shell","environment":{"type":"container_auto","skills":[{"type":"skill_reference","skill_id":"skill_fixture"}]}}]}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read a skill"}]}]}
            """)!.AsObject();
        if (multiAgent) request["providerMetadata"]!["openai"]!["multi_agent"] = new JsonObject { ["enabled"] = true };
        return request;
    }
    private static JsonArray History(JsonNode request, params JsonNode[] parts)
    {
        var messages = request["messages"]!.AsArray();
        messages.Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(parts) });
        return messages;
    }
    private static JsonNode TextPart(JsonNode[] frames, JsonNode delta) => new JsonObject { ["type"] = "text", ["text"] = delta["delta"]!.DeepClone(),
        ["providerMetadata"] = Assert.Single(frames, part => Is(part, "text-end") && JsonNode.DeepEquals(part["id"], delta["id"]))["providerMetadata"]!.DeepClone() };
    private static JsonNode Save(JsonNode input, JsonNode result) => new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available",
        ["toolName"] = input["toolName"]!.DeepClone(), ["toolCallId"] = input["toolCallId"]!.DeepClone(), ["providerExecuted"] = true,
        ["input"] = input["input"]!.DeepClone(), ["output"] = result["output"]!.DeepClone(),
        ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone() };
    private static JsonNode Metadata(string item) => new JsonObject { ["openai"] = new JsonObject { ["nativeItem"] = JsonNode.Parse(item) } };
    private static JsonNode[] Frames(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
    private static bool Is(JsonNode node, string type) => (string?)node["type"] == type;
    private static async Task<string> Post(FixtureHost host, JsonNode request)
    {
        using var response = await host.PostAsync(Chat, request.ToJsonString(), Key, ("OpenAI-Beta", "responses_multi_agent=v1"));
        return await GatewayTests.Success(response);
    }
}
