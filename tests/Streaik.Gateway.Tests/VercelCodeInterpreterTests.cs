using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class VercelCodeInterpreterTests
{
    private const string Chat = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string Container = "/v1/containers/cntr_fixture";
    private const string ContainerFiles = Container + "/files?limit=100&order=desc";
    private static readonly (string, string) Key = ("X-OpenAI-Key", "fixture-key");
    private const string Added = """{"type":"code_interpreter_call","id":"ci_1","container_id":"cntr_fixture","code":null,"outputs":null,"status":"in_progress"}""";
    private const string Result = """{"type":"code_interpreter_call","id":"ci_1","container_id":"cntr_fixture","code":"print(\"hello\")\n","outputs":[{"type":"logs","logs":"hello\n"}],"status":"completed","future_field":7}""";
    private const string Before = """{"type":"message","role":"assistant","id":"msg_before","content":[{"type":"output_text","text":"Calculating","annotations":[]}]}""";
    private const string After = """{"type":"message","role":"assistant","id":"msg_after","content":[{"type":"output_text","text":"Done","annotations":[]}]}""";
    private const string BeforeDelta = """{"type":"response.output_text.delta","item_id":"msg_before","output_index":0,"content_index":0,"delta":"Calculating"}""";
    private const string AfterDelta = """{"type":"response.output_text.delta","item_id":"msg_after","output_index":2,"content_index":0,"delta":"Done"}""";
    private const string Progress = """{"type":"response.code_interpreter_call.interpreting","item_id":"ci_1","output_index":1}""";

    [Fact]
    public async Task Interpreter_progress_and_final_arrive_live_and_saved_history_replays_in_native_order()
    {
        var keys = new EphemeralDataProtectionProvider();
        void Configure(IServiceCollection services) => services.AddStreaikReferences().AddSingleton<IDataProtectionProvider>(keys);
        var pipe = new Pipe();
        var request = Request();
        List<JsonNode> frames = [];
        await using (var host = await FixtureHost.StartAsync(upstream => upstream.Path switch
        {
            Responses => new HttpResponseMessage
            {
                Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } }
            },
            ContainerFiles => FixtureHost.Json("""{"data":[],"has_more":false}"""),
            _ => FixtureHost.Reply(upstream)
        }, Configure))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            async Task Send(params string[] events) => await pipe.Writer.WriteAsync(
                Encoding.UTF8.GetBytes(string.Concat(events.Select(json => $"data: {json}\n\n"))), deadline.Token);

            using var post = new HttpRequestMessage(HttpMethod.Post, Chat)
            {
                Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")
            };
            post.Headers.Add(Key.Item1, Key.Item2);
            var upstreamClosed = false;
            try
            {
                var pendingResponse = host.Client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                await Send(BeforeDelta, Item("added", 1, Added),
                    """{"type":"response.code_interpreter_call_code.delta","item_id":"ci_1","output_index":1,"delta":"print(\""}""",
                    """{"type":"response.code_interpreter_call_code.delta","item_id":"ci_1","output_index":1,"delta":"hello\")\n"}""",
                    """{"type":"response.code_interpreter_call_code.done","item_id":"ci_1","output_index":1,"code":"print(\"hello\")\n"}""",
                    Progress);
                using var response = await pendingResponse;
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
                async Task<JsonNode> ReadThrough(Func<JsonNode, bool> match)
                {
                    while (await reader.ReadLineAsync(deadline.Token) is { } line)
                    {
                        if (Frame(line) is not { } frame) continue;
                        frames.Add(frame);
                        if (match(frame)) return frame;
                    }
                    throw new InvalidOperationException("The gateway ended its stream before the expected frame.");
                }
                var preview = await ReadThrough(IsPreview);
                Assert.Equal("interpreting", (string?)preview["output"]!["status"]);
                Assert.Null(preview["providerMetadata"]);
                Assert.Null(preview["output"]!["outputs"]);
                var staged = Assert.Single(frames, part => Is(part, "tool-input-available"));
                Assert.Equal("print(\"hello\")\n", (string?)staged["input"]!["code"]);
                var codeDeltas = string.Concat(frames.Where(part => Is(part, "tool-input-delta")).Select(part => (string?)part["inputTextDelta"]));
                Assert.Equal("print(\"hello\")\n", (string?)JsonNode.Parse(codeDeltas + "\"}")!["code"]);

                await Send(Item("done", 1, Result), AfterDelta);
                var output = await ReadThrough(IsFinal);
                Assert.True((bool?)output["providerExecuted"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Result), output["output"]));
                Assert.True(JsonNode.DeepEquals(output["output"], output["providerMetadata"]!["openai"]!["nativeItem"]));
                await ReadThrough(part => Is(part, "text-delta") && (string?)part["id"] == "msg_after/0");
                await Send(End("completed", Before, Result, After));
                await pipe.Writer.CompleteAsync();
                upstreamClosed = true;
                await ReadThrough(part => Is(part, "finish"));
            }
            finally { if (!upstreamClosed) await pipe.Writer.CompleteAsync(); }

            var sent = Assert.Single(host.Requests, upstream => upstream.Path == Responses).Body!;
            Assert.True(JsonNode.DeepEquals(request["providerMetadata"]!["openai"]!["tools"], sent["tools"]));
            Assert.True(JsonNode.DeepEquals(request["providerMetadata"]!["openai"]!["include"], sent["include"]));
        }

        Assert.Equal("stop", (string?)Assert.Single(frames, part => Is(part, "finish"))["finishReason"]);
        var final = Assert.Single(frames, IsFinal);
        var card = new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available", ["toolCallId"] = "ci_1",
            ["toolName"] = "code_interpreter", ["providerExecuted"] = true, ["input"] = new JsonObject(),
            ["resultProviderMetadata"] = final["providerMetadata"]!.DeepClone(), ["output"] = final["output"]!.DeepClone() };
        var previewCard = card.DeepClone();
        previewCard["preliminary"] = true; // Even a preview with native-looking metadata cannot be replayed.
        JsonObject Text(string id, string text) => new() { ["type"] = "text", ["text"] = text,
            ["providerMetadata"] = Assert.Single(frames, part => Is(part, "text-end") && (string?)part["id"] == id)["providerMetadata"]!.DeepClone() };
        // The snapshot, not the site's card placement, restores the native ordering.
        var saved = new JsonArray(Text("msg_before/0", "Calculating"), Text("msg_after/0", "Done"), previewCard, card, card.DeepClone());
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = saved });
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        await using var fresh = await FixtureHost.StartAsync(upstream => upstream.Path == Container
            ? FixtureHost.Json("""{"id":"cntr_fixture","status":"active"}""") : FixtureHost.Reply(upstream), Configure);
        using var followup = await fresh.PostAsync(Chat, request.ToJsonString(), Key);
        await GatewayTests.Success(followup);
        Assert.Single(fresh.Requests, upstream => upstream.Path == Container);
        var replay = Assert.Single(fresh.Requests, upstream => upstream.Path == Responses).Body!;
        Assert.False((bool?)replay["store"]);
        Assert.Null(replay["previous_response_id"]);
        var items = replay["input"]!.AsArray();
        Assert.Equal(new string?[] { null, "msg_before", "ci_1", "msg_after", null }, items.Select(part => (string?)part!["id"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Result), items[2]));
        Assert.Equal("cntr_fixture", (string?)replay["tools"]![0]!["container"]);
        Assert.Null(replay["tools"]![0]!["streaik_container_ref"]);

        saved.RemoveAt(4);
        saved.RemoveAt(3);
        using var previewOnly = await fresh.PostAsync(Chat, request.ToJsonString(), Key);
        await GatewayTests.Success(previewOnly);
        Assert.Single(fresh.Requests, upstream => upstream.Path == Container);
        Assert.DoesNotContain(fresh.Requests.Last().Body!["input"]!.AsArray(), item => (string?)item!["type"] == "code_interpreter_call");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interleaved_calls_finish_once_and_only_native_terminal_items_supply_results(bool terminalHasFirstCall)
    {
        var addedSecond = Added.Replace("ci_1", "ci_2", StringComparison.Ordinal);
        var second = Result.Replace("ci_1", "ci_2", StringComparison.Ordinal).Replace("hello", "second", StringComparison.Ordinal);
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            Item("added", 0, Added), Item("added", 1, addedSecond), Progress.Replace("\"output_index\":1", "\"output_index\":0", StringComparison.Ordinal),
            Progress.Replace("ci_1", "ci_2", StringComparison.Ordinal), Item("done", 1, second),
            End("incomplete", terminalHasFirstCall ? [Result, second] : [second])));
        using var response = await host.PostAsync(Chat, Request().ToJsonString(), Key);
        var frames = (await GatewayTests.Success(response)).Split('\n').Select(Frame).OfType<JsonNode>().ToArray();
        Assert.Equal(new[] { "ci_1", "ci_2" }, frames.Where(IsPreview).Select(part => (string?)part["toolCallId"]));
        var finals = frames.Where(IsFinal).ToArray();
        Assert.Equal(new[] { "ci_2", "ci_1" }, finals.Select(part => (string?)part["toolCallId"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(second), finals[0]["output"]));
        Assert.Equal(terminalHasFirstCall ? "completed" : "incomplete", (string?)finals[1]["output"]!["status"]);
        Assert.Equal(terminalHasFirstCall, finals[1]["providerMetadata"] is not null);
    }

    private static JsonNode Request()
    {
        var request = GatewayTests.Request(Chat, "openai/test", true);
        request["providerMetadata"] = JsonNode.Parse("""
            {"openai":{"tools":[{"type":"code_interpreter","container":{"type":"auto"}}],"include":["code_interpreter_call.outputs"]}}
            """);
        return request;
    }

    private static string Item(string evt, int index, string item) => $$"""{"type":"response.output_item.{{evt}}","output_index":{{index}},"item":{{item}}}""";
    private static string End(string status, params string[] output) => $$$"""{"type":"response.{{{status}}}","response":{"id":"resp_fixture","model":"test","status":"{{{status}}}","created_at":1,"output":[{{{string.Join(',', output)}}}]}}""";
    private static JsonNode? Frame(string line) => line.StartsWith("data: {", StringComparison.Ordinal) ? JsonNode.Parse(line[6..]) : null;
    private static bool Is(JsonNode part, string type) => (string?)part["type"] == type;
    private static bool IsPreview(JsonNode part) => Is(part, "tool-output-available") && (bool?)part["preliminary"] == true;
    private static bool IsFinal(JsonNode part) => Is(part, "tool-output-available") && (bool?)part["preliminary"] != true;
}
