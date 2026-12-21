using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class EverrunsT0Tests
{
    private static readonly (string, string) Everruns = ("X-Everruns-Key", "everruns-fixture-pat");
    private static readonly (string, string) T0 = ("X-T0-Key", "t0-fixture-key");
    private const string Agent = "/api/v1/platform/agents/agent_fixture";
    private const string Channel = "/api/v1/channels/channel_live";
    private const string Session = Channel + "/sessions/session_fixture";
    private const string Card = """{"name":"Test","streaming":true,"auth":[{"type":"personal_access_token"}],"input":{"text":true,"images":true,"files":true}}""";
    private const string Channels = """[{"id":"channel_live","agent_id":"agent_fixture","channel_type":"api","enabled":true,"status":"live"}]""";

    [Fact]
    public async Task Discovery_uses_the_PAT_and_lists_only_agents_with_eligible_organizations_channels()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/platform/agents?offset=0&limit=100" => FixtureHost.Json("""{"total":2,"data":[{"id":"agent_denied","name":"No PAT","channels":[{"channel_type":"api","enabled":true,"status":"live"}]}]}"""),
            "/api/v1/platform/agents?offset=1&limit=100" => FixtureHost.Json("""{"total":2,"data":[{"id":"agent_fixture","name":"Available","channels":[{"channel_type":"api","enabled":true,"status":"live"}]}]}"""),
            "/api/v1/platform/agents/agent_denied/channels" => FixtureHost.Json("""[{"id":"channel_disabled","channel_type":"api","enabled":false,"status":"live"},{"id":"channel_key","channel_type":"api","enabled":true,"status":"live"}]"""),
            "/api/v1/channels/channel_key" => FixtureHost.Json("""{"streaming":true,"auth":[{"type":"agent_key"}]}"""),
            Agent + "/channels" => FixtureHost.Json(Channels),
            Channel => FixtureHost.Json(Card),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Everruns);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "everruns/agent_fixture");
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "everruns/agent_denied");
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Everruns.Item2, r.Headers["Authorization"]));
        Assert.DoesNotContain("channel_live", models.ToJsonString());
    }

    [Fact]
    public async Task Everruns_explicit_mode_replays_only_visible_output_and_keeps_the_session()
    {
        var posts = 0;
        await using var host = await Start(request => Common(request, "explicit") ?? (request.Path switch
        {
            Session when request.Method == "GET" => FixtureHost.Json("""{"id":"session_fixture","status":"idle"}"""),
            Session + "/messages" => FixtureHost.Json($$"""{"id":"message_{{++posts}}","session_id":"session_fixture"}""", HttpStatusCode.Created),
            Session + "/sse?after_sequence=0" => FixtureHost.Sse(Event(1, "turn.started", 1), Event(2, "output.message.delta", 1, """{"message_id":"private","delta":"private notes"}""")),
            Session + "/events?after_sequence=2&limit=100" => FixtureHost.Json($$"""{"data":[{{Event(3, "conversation.message", 1, """{"message_id":"visible","text":"public answer"}""")}},{{Event(4, "turn.completed", 1)}}],"has_more":false}"""),
            Session + "/sse?since_id=event_4" => FixtureHost.Sse(Event(4, "turn.completed", 1), Event(5, "turn.started", 2),
                Event(6, "conversation.message", 2, """{"message_id":"visible_next","text":"next answer"}"""), Event(7, "turn.completed", 2)),
            _ => throw new InvalidOperationException(request.Path)
        }));
        using var first = await host.PostAsync("/v1/responses", """{"model":"everruns/agent_fixture","input":"first","everruns":{"title":"Project"}}""", Everruns);
        var response = await Body(first);
        Assert.Equal("completed", (string?)response["status"]);
        Assert.Contains("public answer", response.ToJsonString());
        Assert.DoesNotContain("private notes", response.ToJsonString());
        var receipt = LatestReceipt(response);
        Assert.DoesNotContain("channel_live", receipt.ToJsonString());
        using var next = await PostResponses(host, new JsonArray(receipt.DeepClone(), JsonNode.Parse("""{"role":"user","content":"second"}""")), Everruns);
        Assert.Contains("next answer", await GatewayTests.Success(next));
        var create = Assert.Single(host.Requests, r => r.Path == Channel + "/sessions");
        Assert.Equal("Project", (string?)create.Body!["title"]);
        var messages = host.Requests.Where(r => r.Path == Session + "/messages").ToArray();
        Assert.Equal(new[] { "first", "second" }, messages.Select(r => (string?)r.Body!["message"]!["content"]![0]!["text"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Everruns_chat_completions_preserves_receipt_but_requires_responses_for_approval(bool stream)
    {
        var decided = false;
        await using var host = await Start(request => Common(request) ?? (request.Path switch
        {
            Session + "/messages" => FixtureHost.Json("""{"id":"message_1","session_id":"session_fixture"}""", HttpStatusCode.Created),
            Session + "/sse?after_sequence=0" => FixtureHost.Sse(Event(1, "turn.started", 1), Event(2, "tool.call_requested", 1)),
            Session => FixtureHost.Json(decided ? """{"id":"session_fixture","status":"idle"}""" : """
                {"id":"session_fixture","status":"waitingforinput","pending_approvals":[
                  {"tool_call_id":"call_a","tool_name":"lookup","answerable":true,"arguments":{"query":"a","api_key":"everruns-fixture-pat"}},
                  {"tool_call_id":"call_b","tool_name":"lookup","answerable":true,"arguments":{"query":"b"}}]}
                """),
            Session + "/events?after_sequence=2&limit=100" => FixtureHost.Json("""{"data":[],"has_more":false}"""),
            Session + "/tool-approvals" => Approved(request),
            Session + "/sse?since_id=event_2" => FixtureHost.Sse(Event(3, "output.message.delta", 1, """{"message_id":"answer","delta":"done"}"""), Event(4, "turn.completed", 1)),
            _ => throw new InvalidOperationException(request.Path)
        }));
        using var chat = await host.PostAsync("/v1/chat/completions", $$"""{"model":"everruns/agent_fixture","stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"check"}]}""", Everruns);
        var raw = await GatewayTests.Success(chat);
        Assert.Contains("/v1/responses or /api/chat", raw);
        Assert.DoesNotContain("mcp_approval_request", raw);
        Assert.DoesNotContain(Everruns.Item2, raw);
        var receipt = stream ? Frames(raw).Select(chunk => chunk["choices"]?[0]?["delta"]?["everruns"]).OfType<JsonNode>().Last()
            : JsonNode.Parse(raw)!["choices"]![0]!["message"]!["everruns"]!;

        using var recover = await PostResponses(host, new JsonArray(receipt.DeepClone()), Everruns);
        var pending = await Body(recover);
        Assert.Equal("incomplete", (string?)pending["status"]);
        Assert.DoesNotContain(Everruns.Item2, pending.ToJsonString());
        var approvals = pending["output"]!.AsArray().Where(o => (string?)o?["type"] == "mcp_approval_request").ToArray();
        Assert.Equal(2, approvals.Length);
        var proof = pending["metadata"]!["streaik_mcp_approvals"]!;
        var continuation = new JsonArray(LatestReceipt(pending).DeepClone(), approvals[0]!.DeepClone(), Decision(approvals[0]!, true));
        using var partial = await PostResponses(host, (JsonArray)continuation.DeepClone(), Everruns, proof);
        Assert.Equal(HttpStatusCode.Conflict, partial.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/tool-approvals", StringComparison.Ordinal));
        continuation.Add(approvals[1]!.DeepClone());
        continuation.Add(Decision(approvals[1]!, false));
        using var resume = await PostResponses(host, (JsonArray)continuation.DeepClone(), Everruns, proof);
        Assert.Contains("done", await GatewayTests.Success(resume));
        using var stale = await PostResponses(host, continuation, Everruns, proof);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Single(host.Requests, r => r.Path == Session + "/messages");
        Assert.Single(host.Requests, r => r.Path.EndsWith("/tool-approvals", StringComparison.Ordinal));

        HttpResponseMessage Approved(FixtureHost.UpstreamRequest request)
        {
            var batch = request.Body!["decisions"]!.AsArray();
            Assert.Equal(2, batch.Count);
            Assert.Contains(batch, p => (string?)p?["tool_call_id"] == "call_a" && (string?)p?["decision"] == "allow");
            Assert.Contains(batch, p => (string?)p?["tool_call_id"] == "call_b" && (string?)p?["decision"] == "reject");
            decided = true;
            return FixtureHost.Json("""{"status":"active","resolved":[{"tool_call_id":"call_a","outcome":"allow"},{"tool_call_id":"call_b","outcome":"reject"}]}""");
        }
    }

    [Fact]
    public async Task Everruns_API_Chat_uses_the_existing_provider_approval_parts()
    {
        await using var host = await Start(request => Common(request) ?? (request.Path switch
        {
            Session + "/messages" => FixtureHost.Json("""{"id":"message_1"}""", HttpStatusCode.Created),
            Session + "/sse?after_sequence=0" => FixtureHost.Sse(Event(1, "turn.started", 1), Event(2, "tool.call_requested", 1)),
            Session => FixtureHost.Json("""{"id":"session_fixture","status":"waitingforinput","pending_approvals":[{"tool_call_id":"call_a","tool_name":"lookup","answerable":true,"arguments":{"query":"a"}}]}"""),
            Session + "/events?after_sequence=2&limit=100" => FixtureHost.Json("""{"data":[]}"""),
            Session + "/tool-approvals" => FixtureHost.Json("""{"status":"active","resolved":[{"tool_call_id":"call_a","outcome":"allow"}]}"""),
            Session + "/sse?since_id=event_2" => FixtureHost.Sse(Event(3, "output.message.delta", 1, """{"message_id":"answer","delta":"done"}"""), Event(4, "turn.completed", 1)),
            _ => throw new InvalidOperationException(request.Path)
        }));
        var chat = JsonNode.Parse("""
            {"id":"everruns-test-chat","model":"everruns/agent_fixture","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"check"}]}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Everruns);
        var raw = await GatewayTests.Success(first);
        var chunks = Frames(raw).ToArray();
        var approval = chunks.Single(item => (string?)item["type"] == "tool-approval-request");
        var proposal = chunks.Single(item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], approval["toolCallId"]));
        var receipt = chunks.Last(item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("everruns-session-", StringComparison.Ordinal) == true);
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "everruns_session", ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = proposal["toolName"]!.DeepClone(), ["state"] = "approval-responded",
                ["providerExecuted"] = true, ["toolCallId"] = proposal["toolCallId"]!.DeepClone(), ["input"] = proposal["input"]!.DeepClone(),
                ["toolMetadata"] = proposal["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true } }) });
        using var resumed = await host.PostAsync("/api/chat", chat.ToJsonString(), Everruns);
        Assert.Contains("done", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, r => r.Path == Session + "/messages");
        Assert.Single(host.Requests, r => r.Path == Session + "/tool-approvals");
    }

    [Theory]
    [InlineData("accept", "answered")]
    [InlineData("decline", "declined")]
    public async Task Everruns_translates_only_native_questions_and_can_answer_or_decline(string action, string status)
    {
        await using var host = await Start(request => Common(request) ?? (request.Path switch
        {
            Session + "/messages" => FixtureHost.Json("""{"id":"message_1"}""", HttpStatusCode.Created),
            Session + "/sse?after_sequence=0" => FixtureHost.Sse(Event(1, "turn.started", 1), Event(2, "tool.call_requested", 1)),
            Session => FixtureHost.Json("""
                {"id":"session_fixture","status":"waitingforinput","pending_questions":[{"tool_call_id":"call_question","questions":[
                  {"kind":"choice","id":"area","header":"Area","question":"Choose an area","options":[{"label":"Europe"},{"label":"Asia"}]},
                  {"kind":"text","id":"details","header":"Details","question":"Write a short note"}]}]}
                """),
            Session + "/events?after_sequence=2&limit=100" => FixtureHost.Json("""{"data":[]}"""),
            Session + "/question-answers" => FixtureHost.Json($$"""{"status":"{{status}}","session_status":"active"}"""),
            Session + "/sse?since_id=event_2" => FixtureHost.Sse(Event(3, "turn.completed", 1)),
            _ => throw new InvalidOperationException(request.Path)
        }));
        using var first = await host.PostAsync("/v1/responses", """{"model":"everruns/agent_fixture","input":"ask"}""", Everruns);
        var response = await Body(first);
        var form = response["output"]!.AsArray().Single(o => (string?)o?["name"] == "ai_input_required")!;
        var schema = JsonNode.Parse((string)form["arguments"]!)!;
        Assert.Equal("form", (string?)schema["mode"]);
        Assert.Equal("Europe", (string?)schema["requestedSchema"]!["properties"]!["question_1"]!["enum"]![0]);
        var output = new JsonObject { ["action"] = action, ["content"] = new JsonObject { ["question_1"] = "Europe", ["question_2"] = "A note" } };
        using var resume = await PostResponses(host, new JsonArray(LatestReceipt(response).DeepClone(), new JsonObject
        {
            ["type"] = "function_call_output", ["call_id"] = form["call_id"]!.DeepClone(), ["output"] = output.ToJsonString()
        }), Everruns);
        Assert.Equal("completed", (string?)(await Body(resume))["status"]);
        var reply = Assert.Single(host.Requests, r => r.Path == Session + "/question-answers").Body!;
        Assert.Equal(status, (string?)reply["status"]);
        Assert.Equal("call_question", (string?)reply["tool_call_id"]);
        if (action == "decline") Assert.Empty(reply["answers"]!.AsArray());
        else
        {
            Assert.Equal("area", (string?)reply["answers"]![0]!["id"]);
            Assert.Equal("Europe", (string?)reply["answers"]![0]!["selected"]![0]);
            Assert.Equal("A note", (string?)reply["answers"]![1]!["other_text"]);
        }
        Assert.Single(host.Requests, r => r.Path == Session + "/messages");
    }

    [Fact]
    public async Task T0_buffers_the_native_SSE_turn_reconnects_and_reuses_the_existing_session()
    {
        var requestCount = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => FixtureHost.Json("""{"id":"t0_session","state":"ready"}""", HttpStatusCode.Created),
            "/v1/sessions/t0_session/messages" => FixtureHost.Json($$"""{"turn_id":"turn_{{++requestCount}}","session_id":"t0_session","state":"working"}""", HttpStatusCode.Accepted),
            "/v1/sessions/t0_session/events" => request.Headers.GetValueOrDefault("Last-Event-ID") switch
            {
                null => T0Events((1, "turn.started", """{"turn_id":"turn_1"}"""), (2, "text.delta", """{"turn_id":"turn_1","text":"hel"}""")),
                "2" => T0Events((2, "text.delta", """{"turn_id":"turn_1","text":"hel"}"""), (3, "text.delta", """{"turn_id":"other","text":"ignore"}"""),
                    (4, "text.delta", """{"turn_id":"turn_1","text":"lo"}"""), (5, "turn.completed", """{"turn_id":"turn_1","usage":{"tokens_in":6,"tokens_out":4,"cache_read":2,"cache_write":1,"session_seconds":5}}""")),
                "5" => T0Events((6, "turn.started", """{"turn_id":"turn_2"}"""), (7, "text.delta", """{"turn_id":"turn_2","text":"again"}"""),
                    (8, "turn.completed", """{"turn_id":"turn_2"}""")),
                _ => throw new InvalidOperationException(request.Path)
            },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"t0/core","input":"hello","t0":{"name":"Test","ttl":120}}""", T0);
        var result = await Body(first);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Contains("hello", result.ToJsonString());
        Assert.DoesNotContain("ignore", result.ToJsonString());
        Assert.Equal(10, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(2, (int?)result["usage"]!["input_tokens_details"]!["cached_tokens"]);
        Assert.Equal(5, (int?)result["providerMetadata"]!["t0"]!["usage"]!["session_seconds"]);

        var history = new JsonArray(JsonNode.Parse("""{"role":"user","content":"hello"}"""), new JsonObject
        {
            ["role"] = "assistant", ["content"] = "hello", ["t0"] = LatestReceipt(result).DeepClone()
        }, JsonNode.Parse("""{"role":"user","content":"continue"}"""));
        using var resumed = await host.PostAsync("/v1/chat/completions", new JsonObject { ["model"] = "t0/core", ["stream"] = true, ["messages"] = history }.ToJsonString(), T0);
        var raw = await GatewayTests.Success(resumed);
        Assert.Contains("again", raw);
        Assert.Contains("t0_session", raw);
        Assert.DoesNotContain("tool-approval", raw);
        var create = Assert.Single(host.Requests, r => r.Path == "/v1/sessions");
        Assert.Equal(120, (int?)create.Body!["ttl"]);
        Assert.Equal("core", (string?)create.Body!["model"]);
        Assert.Equal(new[] { "hello", "continue" }, host.Requests.Where(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)).Select(r => (string?)r.Body!["content"]));
        Assert.All(host.Requests.Where(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)), r => Assert.True((bool?)r.Body!["stream"]));
        Assert.DoesNotContain(host.Requests, r => r.Method == "DELETE");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gateway_request_cancellation_stops_only_the_admitted_turn(bool everruns)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var requestAborted = new CancellationTokenSource();
        var pipe = new System.IO.Pipelines.Pipe();
        var active = everruns ? Session : "/v1/sessions/t0_session";
        var stop = active + (everruns ? "/cancel" : "/interrupt");
        await using var host = await Start(request => Common(request) ?? (request.Path switch
        {
            "/v1/sessions" => FixtureHost.Json("""{"id":"t0_session"}""", HttpStatusCode.Created),
            var path when path == active + "/messages" => FixtureHost.Json(everruns ? """{"id":"message_1"}""" : """{"turn_id":"turn_1","session_id":"t0_session"}"""),
            var path when path.StartsWith(active + (everruns ? "/sse?" : "/events"), StringComparison.Ordinal) => Open(),
            var path when path == stop && request.Method == "POST" => Cancel(),
            _ => throw new InvalidOperationException(request.Path)
        }), app => app.Use(next => context =>
        {
            context.RequestAborted = requestAborted.Token;
            return next(context);
        }));
        using var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 }) { BaseAddress = host.Client.BaseAddress };
        var model = everruns ? "everruns/agent_fixture" : "t0/core";
        var key = everruns ? Everruns : T0;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent($$"""{"model":"{{model}}","input":"stop this turn","stream":true}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(key.Item1, key.Item2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await opened.Task.WaitAsync(timeout.Token);
            await requestAborted.CancelAsync();
            try { await cancelled.Task.WaitAsync(timeout.Token); }
            finally { await pipe.Writer.CompleteAsync(); }
        }
        Assert.Single(host.Requests, r => r.Path == stop);
        Assert.DoesNotContain(host.Requests, r => r.Method == "DELETE");

        HttpResponseMessage Open()
        {
            opened.TrySetResult();
            return new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new("text/event-stream") } } };
        }

        HttpResponseMessage Cancel()
        {
            cancelled.TrySetResult();
            return new(HttpStatusCode.NoContent);
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, Action<WebApplication>? configureApp = null)
        => FixtureHost.StartAsync(handler, configure: services => services.AddEverruns().AddT0().AddStreaikReferences(), configureApp: configureApp,
            additionalHttpClients: ["everruns", "t0"]);

    private static HttpResponseMessage? Common(FixtureHost.UpstreamRequest request, string mode = "direct") => request.Path switch
    {
        Agent => FixtureHost.Json($$"""{"id":"agent_fixture","communication":"{{mode}}"}"""),
        Agent + "/channels" => FixtureHost.Json(Channels),
        Channel => FixtureHost.Json(Card),
        Channel + "/sessions" => FixtureHost.Json("""{"id":"session_fixture","status":"idle"}""", HttpStatusCode.Created),
        _ => null
    };

    private static string Event(int sequence, string type, int turn, string data = "{}") =>
        $$"""{"sequence":{{sequence}},"id":"event_{{sequence}}","type":"{{type}}","session_id":"session_fixture","context":{"turn_id":"turn_{{turn}}","input_message_id":"message_{{turn}}"},"data":{{data}}}""";

    private static HttpResponseMessage T0Events(params (int Sequence, string Type, string Body)[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(events.Select(e => $"id: {e.Sequence}\nevent: {e.Type}\ndata: {e.Body}\n\n")), Encoding.UTF8, "text/event-stream")
    };

    private static JsonObject Decision(JsonNode item, bool approve) => new()
    {
        ["type"] = "mcp_approval_response", ["approval_request_id"] = item["id"]!.DeepClone(), ["approve"] = approve
    };

    private static JsonNode LatestReceipt(JsonNode response) => response["output"]!.AsArray().Last(o => (string?)o?["type"] == "mcp_call")!;
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static IEnumerable<JsonNode> Frames(string raw) => raw.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!);

    private static Task<HttpResponseMessage> PostResponses(FixtureHost host, JsonArray input, (string, string) key, JsonNode? proof = null)
    {
        var body = new JsonObject { ["model"] = "everruns/agent_fixture", ["input"] = input };
        if (proof is not null) body["streaik_mcp_approvals"] = proof.DeepClone();
        return host.PostAsync("/v1/responses", body.ToJsonString(), key);
    }
}
