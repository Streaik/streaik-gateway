using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class NaiveTests
{
    private const string Model = "naive/agt_test", Session = "/v1/sessions/ses_test";
    private static readonly (string, string) Key = ("X-Naive-Key", "naive-fixture-key");

    [Fact]
    public async Task Discovery_uses_the_caller_key_and_opaque_pagination()
    {
        var index = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.Equal(index == 0 ? "/v1/agents?limit=100" : "/v1/agents?limit=100&after=next%2Fkey", request.Path);
            return ++index == 1 ? FixtureHost.Json("""{"data":[{"id":"agt_test","name":"Test"}],"has_more":true,"next_cursor":"next/key"}""")
                : FixtureHost.Json("""{"data":[{"id":"agt_other","name":"Other"}],"has_more":false,"next_cursor":null}""");
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("naive/", await GatewayTests.Success(anonymous));
        using var result = await host.GetAsync("/v1/models", Key);
        var models = await GatewayTests.Success(result);
        Assert.Contains(Model, models);
        Assert.Contains("naive/agt_other", models);
        Assert.Equal(2, index);
    }

    [Fact]
    public async Task Reconnect_deduplicates_and_continues_with_a_caller_bound_receipt()
    {
        var sent = false;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => Create(request),
            Session + "/stream?after_seq=0" => FixtureHost.Sse(Event(1, "session.running"), Event(2, "message.delta", """{"content":"first "}""")),
            Session + "/stream?after_seq=2" => FixtureHost.Sse(Event(2, "message.delta", """{"content":"first "}"""), Event(3, "message.completed", """{"content":"first reply"}"""), Idle(4)),
            Session + "/stream?after_seq=5" => FixtureHost.Sse(Event(6, "session.running"), Event(7, "message.completed", """{"content":"second reply"}"""), Idle(8)),
            Session => State(sent ? 8 : 4, "idle", "end_turn"),
            Session + "/messages" => Send(request),
            _ => throw new InvalidOperationException(request.Method + " " + request.Path)
        });

        using var first = await host.PostAsync("/v1/responses", """
            {"model":"naive/agt_test","input":"First","naive":{"agent_version":2,"mode":"plan","idempotency_key":"request-one","budget_micro_usd":12345}}
            """, Key);
        var output = JsonNode.Parse(await GatewayTests.Success(first))!;
        Assert.Contains("first reply", output.ToJsonString());
        Assert.DoesNotContain("first first", output.ToJsonString());
        var receipt = LatestReceipt(output);
        var body = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(receipt.DeepClone(), new JsonObject { ["role"] = "user", ["content"] = "Second" }) };
        using var foreign = await host.PostAsync("/v1/responses", body.ToJsonString(), (Key.Item1, "different-key"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var follow = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        Assert.Contains("second reply", await GatewayTests.Success(follow));
        Assert.Single(host.Requests, r => r.Path == "/v1/sessions");
        Assert.Single(host.Requests, r => r.Path == Session + "/messages");
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/cancel"));

        HttpResponseMessage Create(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("agt_test", (string?)request.Body?["agent_id"]);
            Assert.Equal("First", (string?)request.Body?["message"]);
            Assert.Equal("plan", (string?)request.Body?["mode"]);
            Assert.Equal(12345, (int?)request.Body?["budget_micro_usd"]);
            Assert.Equal("request-one", request.Headers["Idempotency-Key"]);
            return State(0, "queued");
        }

        HttpResponseMessage Send(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Second", (string?)request.Body?["message"]);
            Assert.True(request.Headers.ContainsKey("Idempotency-Key"));
            sent = true;
            return FixtureHost.Json("""{"session_id":"ses_test","status":"running","accepted_seq":5}""", HttpStatusCode.Accepted);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Parked_actions_round_trip_only_against_the_current_action(bool question)
    {
        var sent = false;
        var extra = question ? """{"tool_call_id":"call_test","name":"ask_operator","kind":"question","parked_seq":1,"question":{"prompt":"Where?","fields":[{"key":"city","label":"City","type":"text"}]}}"""
            : """{"tool_call_id":"call_test","name":"read_calendar","args":{"limit":1},"parked_seq":1}""";
        var reason = question ? "awaiting_answer" : "awaiting_approval";
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => State(0, "queued"),
            Session + "/stream?after_seq=2" => FixtureHost.Sse(Event(3, "session.running"), Event(4, "message.completed", """{"content":"Resumed"}"""), Idle(5)),
            Session + "/stream?after_seq=0" => FixtureHost.Sse(Event(1, "session.running"), Idle(2, reason, extra)),
            Session => sent ? State(5, "idle", "end_turn") : State(2, "idle", reason, extra),
            Session + "/answers" or Session + "/tool_confirmations" => Decide(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"naive/agt_test","input":"Start"}""", Key);
        var response = JsonNode.Parse(await GatewayTests.Success(first))!;
        var pending = Assert.Single(response["output"]!.AsArray(), item => (string?)item?["type"] == (question ? "function_call" : "mcp_approval_request"))!;
        JsonObject decision = question ? new() { ["type"] = "function_call_output", ["call_id"] = pending["call_id"]!.DeepClone(),
            ["output"] = """{"action":"accept","content":{"city":"Utrecht"}}""" }
            : new() { ["type"] = "mcp_approval_response", ["approval_request_id"] = pending["id"]!.DeepClone(), ["approve"] = true };
        var payload = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(LatestReceipt(response).DeepClone(), decision) };
        if (!question)
        {
            payload["input"]!.AsArray().Insert(1, pending.DeepClone());
            payload["streaik_mcp_approvals"] = response["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        }
        var continuation = payload.ToJsonString();
        using var reply = await host.PostAsync("/v1/responses", continuation, Key);
        Assert.Contains("Resumed", await GatewayTests.Success(reply));
        using var stale = await host.PostAsync("/v1/responses", continuation, Key);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        HttpResponseMessage Decide(FixtureHost.UpstreamRequest request)
        {
            Assert.False(sent);
            sent = true;
            Assert.Equal("call_test", (string?)request.Body?["tool_call_id"]);
            if (question) Assert.Equal("Utrecht", (string?)request.Body?["answers"]?["city"]);
            else Assert.Equal("allow", (string?)request.Body?["decision"]);
            return State(2, "queued");
        }
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"naive/agt_test","messages":[{"role":"user","parts":[{"type":"text","text":"Run"}]}]}""")]
    [InlineData("/v1/messages", """{"model":"naive/agt_test","max_tokens":100,"stream":true,"messages":[{"role":"user","content":"Run"}]}""")]
    [InlineData("/v1/chat/completions", """{"model":"naive/agt_test","stream":true,"messages":[{"role":"user","content":"Run"}]}""")]
    public async Task Chat_bridges_preserve_output_and_session_receipt(string route, string body)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => State(0, "queued"),
            Session + "/stream?after_seq=0" => FixtureHost.Sse(Event(1, "session.running"), Event(2, "message.completed", """{"content":"Answer"}"""), Idle(3)),
            Session => State(3, "completed", "end_turn"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(route, body, Key);
        var output = await GatewayTests.Success(response);
        Assert.Contains("Answer", output);
        Assert.Contains("naive_session", output);
        Assert.DoesNotContain(Key.Item2, output);
    }

    [Fact]
    public async Task Api_chat_replays_the_receipt_and_sends_only_the_new_message()
    {
        var sent = false;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => State(0, "queued"),
            Session + "/stream?after_seq=0" => FixtureHost.Sse(Event(1, "session.running"), Event(2, "message.completed", """{"content":"First"}"""), Idle(3)),
            Session + "/stream?after_seq=4" => FixtureHost.Sse(Event(5, "session.running"), Event(6, "message.completed", """{"content":"Next"}"""), Idle(7)),
            Session => State(sent ? 7 : 3, "idle", "end_turn"),
            Session + "/messages" => Send(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string firstTurn = """{"role":"user","id":"u1","parts":[{"type":"text","text":"Original"}]}""";
        using var first = await host.PostAsync("/api/chat", $$"""{"model":"naive/agt_test","id":"chat","messages":[{{firstTurn}}]}""", Key);
        var frames = (await GatewayTests.Success(first)).Split('\n').Where(x => x.StartsWith("data: {")).Select(x => JsonNode.Parse(x[6..])!).ToArray();
        var inputs = frames.Where(x => (string?)x["type"] == "tool-input-available" && (string?)x["toolName"] == "naive_session").ToArray();
        var id = (string)inputs.Last()["toolCallId"]!;
        var result = Assert.Single(frames, x => (string?)x["type"] == "tool-output-available" && (string?)x["toolCallId"] == id);
        var assistant = new JsonObject { ["id"] = "a1", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "naive_session", ["state"] = "output-available", ["toolCallId"] = id,
            ["providerExecuted"] = true, ["input"] = inputs.Last()["input"]?.DeepClone(), ["output"] = result["output"]!.DeepClone()
        }) };
        using var follow = await host.PostAsync("/api/chat", $$"""
            {"model":"naive/agt_test","id":"chat","messages":[{{firstTurn}},{{assistant.ToJsonString()}},{"role":"user","id":"u2","parts":[{"type":"text","text":"Continue"}]}]}
            """, Key);
        Assert.Contains("Next", await GatewayTests.Success(follow));
        Assert.Single(host.Requests, r => r.Path == "/v1/sessions");

        HttpResponseMessage Send(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Continue", (string?)request.Body?["message"]);
            sent = true;
            return FixtureHost.Json("""{"session_id":"ses_test","status":"running","accepted_seq":4}""", HttpStatusCode.Accepted);
        }
    }

    [Theory]
    [InlineData("interrupt", "idle")]
    [InlineData("cancel", "cancelled")]
    public async Task Stops_only_on_explicit_control_and_keeps_the_receipt(string action, string state)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => State(0, "queued"),
            Session + "/stream?after_seq=0" => FixtureHost.Sse(Event(1, "session.running"), Idle(2, "budget_paused")),
            Session => State(2, "idle", "budget_paused"),
            _ when request.Path == Session + "/" + action && request.Method == "POST" => State(3, state, "interrupted"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"naive/agt_test","input":"Start"}""", Key);
        var before = JsonNode.Parse(await GatewayTests.Success(first))!;
        Assert.Equal("incomplete", (string?)before["status"]);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/interrupt") || r.Path.EndsWith("/cancel"));
        var request = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(LatestReceipt(before).DeepClone()),
            ["naive"] = new JsonObject { ["session_action"] = action } };
        using var stop = await host.PostAsync("/v1/responses", request.ToJsonString(), Key);
        var after = JsonNode.Parse(await GatewayTests.Success(stop))!;
        Assert.Contains("interrupted", after.ToJsonString());
        Assert.NotNull(LatestReceipt(after));
        Assert.Single(host.Requests, r => r.Path.EndsWith("/" + action));
    }

    private static JsonNode LatestReceipt(JsonNode response) => response["output"]!.AsArray().Last(part => (string?)part?["name"] == "naive_session")!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddNaive().AddStreaikReferences(), additionalHttpClients: ["naive"]);
    private static HttpResponseMessage State(int seq, string status, string reason = "", string pending = "") => FixtureHost.Json($$$"""
        {"id":"ses_test","agent_id":"agt_test","agent_version":2,"status":"{{{status}}}","stop_reason":"{{{reason}}}","last_seq":{{{seq}}},"pending_actions":[{{{pending}}}]}
        """);
    private static string Event(int seq, string name, string data = "{}") => $$$"""{"id":"evt_{{{seq}}}","seq":{{{seq}}},"type":"{{{name}}}","session_id":"ses_test","data":{{{data}}}}""";
    private static string Idle(int seq, string reason = "end_turn", string pending = "") => Event(seq, "session.idle",
        $$$"""{"stop_reason":"{{{reason}}}","pending_actions":[{{{pending}}}],"structured_output":null}""");
}
