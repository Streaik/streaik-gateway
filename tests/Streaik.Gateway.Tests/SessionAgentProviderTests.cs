using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class SessionAgentProviderTests
{
    private const string Responses = "/v1/responses", Chat = "/v1/chat/completions", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Latent = "/v1/agents/sessions", Cloude = "/v1/sessions";
    private const string LatentSession = Latent + "/ags_test", CloudeStream = Cloude + "/session_test/messages/stream";
    private const string NativeModel = "latentrouter/bedrock-anthropic/anthropic/claude-sonnet-5";
    private const string LatentModel = "latentstack/" + NativeModel;
    private const string LatentStart = """
        {"model":"latentstack/latentrouter/bedrock-anthropic/anthropic/claude-sonnet-5","input":"first","latentstack":{"agent":{"model":"ignored-override","future":[1]},"idempotencyKey":"task-1","metadata":{"customer":"test"}}}
        """;
    private static readonly (string, string) LsKey = ("X-LatentStack-Key", "ls-fixture-key");
    private static readonly (string, string) CcKey = ("X-CloudeCodes-Key", "cloude-fixture-token");

    [Fact]
    public async Task Discovery_uses_existing_key_scoping()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json($$"""
            {"object":"list","data":[{"id":"{{NativeModel}}","object":"model","owned_by":"LatentStack"}]}
            """) : throw new InvalidOperationException(r.Path));
        var noKey = await Body(await host.GetAsync("/v1/models"));
        Assert.DoesNotContain(LatentModel, noKey.ToJsonString());
        Assert.DoesNotContain("cloudecodes/agent", noKey.ToJsonString());
        using var models = await host.GetAsync("/v1/models", LsKey, CcKey);
        var modelIds = (await Body(models))["data"]!.AsArray();
        foreach (var id in new[] { LatentModel, "cloudecodes/agent" })
        {
            var model = Assert.Single(modelIds, m => (string?)m?["id"] == id)!;
            Assert.Contains("agent", model["tags"]!.ToJsonString());
        }
        var discovery = Assert.Single(host.Requests);
        Assert.Equal("GET", discovery.Method);
        Assert.Equal("latentstack.dev", discovery.Host);
        Assert.Equal("Bearer " + LsKey.Item2, discovery.Headers["Authorization"]);
        Assert.DoesNotContain(modelIds, m => (string?)m?["id"] == "latentstack/agent");
    }

    [Fact]
    public async Task LatentStack_reconnects_without_repeating_the_input_and_replays_the_receipt()
    {
        await using var host = await Start(r => r.Path switch
        {
            Latent => LatentCreated(r),
            LatentSession + "/events?after=0" => FixtureHost.Sse("""{"type":"session.status","status":"idle"}""",
                L(1, "run.started"), L(2, "text.ended", """{"text":"first answer"}""")),
            LatentSession + "/events?after=2" => FixtureHost.Sse(L(2, "text.ended", """{"text":"first answer"}"""),
                L(3, "step.ended", """{"tokens":{"input":7,"output":2,"cache_read":1}}"""),
                L(4, "run.completed", """{"future":{"keep":true,"api_key":"removed"},"note":"ls-fixture-key"}""")),
            LatentSession => FixtureHost.Json("""{"id":"ags_test","status":"paused","last_seq":4}"""),
            LatentSession + "/events" => LatentInput(r, """{"type":"message","text":"follow"}"""),
            LatentSession + "/events?after=4" => FixtureHost.Sse(L(5, "text.ended", """{"text":"follow-up answer"}"""), L(6, "run.completed")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync(Responses, LatentStart, LsKey);
        var result = await Body(start);
        Assert.Equal(8, (int?)result["usage"]?["input_tokens"]);
        Assert.True((bool?)result["providerMetadata"]?["latentstack"]?["raw"]?["data"]?["future"]?["keep"]);
        Assert.DoesNotContain("removed", result.ToJsonString());
        Assert.DoesNotContain(LsKey.Item2, result.ToJsonString());
        Assert.Single(result["output"]!.AsArray(), item => (string?)item?["type"] == "message");
        var receipt = LatestReceipt(result, "latentstack_session");
        var follow = new JsonObject { ["model"] = LatentModel, ["input"] = new JsonArray(receipt.DeepClone(), User("follow")) };
        var otherModel = follow.DeepClone();
        otherModel["model"] = "latentstack/latentrouter/gemini/gemini-3.1-pro-preview";
        using var wrongModel = await host.PostAsync(Responses, otherModel.ToJsonString(), LsKey);
        Assert.Equal(HttpStatusCode.Forbidden, wrongModel.StatusCode);
        using var foreign = await host.PostAsync(Responses, follow.ToJsonString(), (LsKey.Item1, "other-key"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var next = await host.PostAsync(Responses, follow.ToJsonString(), LsKey);
        Assert.Contains("follow-up answer", await GatewayTests.Success(next));
        Assert.Single(host.Requests, r => r.Path == Latent);
        Assert.Single(host.Requests, r => r.Path == LatentSession + "/events");
    }

    [Theory]
    [InlineData(true, "once")]
    [InlineData(false, "reject")]
    public async Task LatentStack_submits_only_live_approvals_and_resumes_the_same_run(bool allow, string decision)
    {
        var approved = false;
        await using var host = await Start(r => r.Path switch
        {
            Latent => LatentCreated(r),
            LatentSession + "/events?after=0" => FixtureHost.Sse(L(1, "approval.requested", """{"request_id":"historical"}"""),
                """{"type":"approval.requested","request_id":"per_live","action":"read","resources":["report.md"],"metadata":{"safe":true}}"""),
            LatentSession + "/events?after=1" when !approved => FixtureHost.Sse("""
                {"type":"session.status","status":"waiting","pending_approvals":[{"request_id":"per_live","action":"read","resources":["report.md"]}]}
                """),
            LatentSession + "/events?after=1" => FixtureHost.Sse(L(2, "text.ended", """{"text":"resumed"}"""), L(3, "run.completed")),
            LatentSession + "/events" => Reply(r),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync(Responses, LatentStart, LsKey);
        var result = await Body(start);
        Assert.Equal("incomplete", (string?)result["status"]);
        var item = Assert.Single(result["output"]!.AsArray(), o => (string?)o?["type"] == "mcp_approval_request")!;
        var follow = new JsonObject { ["model"] = LatentModel, ["input"] = new JsonArray(
            LatestReceipt(result, "latentstack_session").DeepClone(), item.DeepClone(),
            new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = item["id"]!.DeepClone(), ["approve"] = allow }) };
        using var unsigned = await host.PostAsync(Responses, follow.ToJsonString(), LsKey);
        Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);
        follow["streaik_mcp_approvals"] = result["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        using var resumed = await host.PostAsync(Responses, follow.ToJsonString(), LsKey);
        Assert.Contains("resumed", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, r => r.Method == "POST" && r.Path == LatentSession + "/events");

        HttpResponseMessage Reply(FixtureHost.UpstreamRequest request)
        {
            approved = true;
            return LatentInput(request, $$"""{"type":"approval","request_id":"per_live","reply":"{{decision}}"}""");
        }
    }

    [Fact]
    public async Task LatentStack_session_control_cancels_the_run_without_deleting_the_session()
    {
        var cancelled = false;
        await using var host = await Start(r => r.Path switch
        {
            Latent => LatentCreated(r),
            LatentSession + "/events?after=0" => FixtureHost.Sse(L(1, "run.started"),
                """{"type":"approval.requested","request_id":"per_one","action":"read","resources":[]}"""),
            LatentSession => FixtureHost.Json(cancelled ? """{"id":"ags_test","status":"idle","last_seq":2}"""
                : """{"id":"ags_test","status":"waiting","last_seq":1}"""),
            LatentSession + "/events" when !cancelled => Cancel(r),
            LatentSession + "/events" => LatentInput(r, """{"type":"message","text":"after cancel"}"""),
            LatentSession + "/events?after=2" => FixtureHost.Sse(L(3, "text.ended", """{"text":"still here"}"""), L(4, "run.completed")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync(Responses, LatentStart, LsKey);
        var result = await Body(start);
        var control = new JsonObject { ["model"] = LatentModel, ["latentstack"] = new JsonObject {
            ["session_reference"] = LatestReceipt(result, "latentstack_session")["output"]!["receipt"]!.DeepClone(),
            ["session_input"] = new JsonObject { ["submission_id"] = Guid.NewGuid().ToString(), ["cancel"] = true } } };
        using var stop = await host.PostAsync(Responses, control.ToJsonString(), LsKey);
        Assert.True((bool?)(await Body(stop))["accepted"]);
        using var stale = await host.PostAsync(Responses, control.ToJsonString(), LsKey);
        Assert.False((bool?)(await Body(stale))["accepted"]);
        var follow = new JsonObject { ["model"] = LatentModel, ["input"] = new JsonArray(
            LatestReceipt(result, "latentstack_session").DeepClone(), User("after cancel")) };
        using var next = await host.PostAsync(Responses, follow.ToJsonString(), LsKey);
        Assert.Contains("still here", await GatewayTests.Success(next));
        Assert.DoesNotContain(host.Requests, r => r.Method == "DELETE");

        HttpResponseMessage Cancel(FixtureHost.UpstreamRequest request)
        {
            cancelled = true;
            return LatentInput(request, """{"type":"cancel"}""");
        }
    }

    [Fact]
    public async Task CloudeCodes_Vercel_events_emit_provider_executed_tools_and_resume_with_since()
    {
        await using var host = await Start(r => r.Path switch
        {
            Cloude => FixtureHost.Json("""{"ok":true,"session":{"id":"session_test"}}"""),
            CloudeStream => Named(("1", "session.run.start", """{"runId":"run_one"}"""),
                ("2", "assistant", """{"message":{"id":"msg_1","content":[{"type":"tool_use","id":"tool_1","name":"Read","input":{"file":"report.md"}}]}}""")),
            Cloude + "/session_test/events?since=2" => Named(("2", "assistant", """{"text":"duplicate"}"""),
                ("3", "user", """{"message":{"content":[{"type":"tool_result","tool_use_id":"tool_1","content":"report read"}]}}"""),
                ("4", "assistant", """{"message":{"content":[{"type":"text","text":"done"}]}}"""),
                ("5", "result.success", """{"ok":true,"artifacts":[{"downloadPath":"/v1/projects/test/files?path=report.md"}],"future":true,"apiKey":"remove"}"""),
                ("6", "session.run.exit", """{"exitCode":0}""")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Vercel, """
            {"id":"cc-test","model":"cloudecodes/agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"check"}]}],
            "providerMetadata":{"cloudecodes":{"projectId":"test","maxTurns":6,"future":{"items":[1,2]}}}}
            """, CcKey);
        var raw = await GatewayTests.Success(response);
        Assert.DoesNotContain("duplicate", raw);
        Assert.DoesNotContain("\"remove\"", raw);
        Assert.Contains("downloadPath", raw);
        var chunks = Frames(raw);
        Assert.Contains(chunks, frame => (string?)frame["toolName"] == "Read" && (bool?)frame["providerExecuted"] == true);
        Assert.Contains(chunks, frame => (string?)frame["type"] == "tool-output-available" && frame.ToJsonString().Contains("report read"));
        Assert.Contains(chunks, frame => (string?)frame["delta"] == "done");
        Assert.Single(host.Requests, r => r.Path == CloudeStream);
        var create = Assert.Single(host.Requests, r => r.Path == Cloude);
        Assert.Equal("Bearer " + CcKey.Item2, create.Headers["Authorization"]);
        Assert.Equal(2, (int?)create.Body!["future"]!["items"]![1]);
        Assert.Equal("check", (string?)Assert.Single(host.Requests, r => r.Path == CloudeStream).Body!["prompt"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task CloudeCodes_native_bridges_transfer_the_receipt_to_responses(string route, bool stream)
    {
        var turns = 0;
        await using var host = await Start(r => r.Path switch
        {
            Cloude => FixtureHost.Json("""{"session":{"id":"session_test"}}"""),
            CloudeStream => Named(("1", "assistant", ++turns == 1 ? """{"text":"first answer"}""" : """{"text":"continued"}"""),
                ("2", "session.run.exit", """{"exitCode":0}""")),
            _ => throw new InvalidOperationException(r.Path)
        });
        var request = new JsonObject { ["model"] = "cloudecodes/agent", ["stream"] = stream, ["messages"] = new JsonArray(User("first")) };
        if (route == Messages) request["max_tokens"] = 128;
        using var first = await host.PostAsync(route, request.ToJsonString(), CcKey);
        var raw = await GatewayTests.Success(first);
        Assert.Contains("first answer", raw);
        JsonNode receipt;
        if (route == Chat)
        {
            receipt = stream ? Frames(raw).Select(x => x["choices"]?[0]?["delta"]?["cloudecodes"]).OfType<JsonNode>().Last()
                : JsonNode.Parse(raw)!["choices"]![0]!["message"]!["cloudecodes"]!;
        }
        else
        {
            IEnumerable<JsonNode?> blocks = stream ? Frames(raw).Select(x => x["content_block"]) : JsonNode.Parse(raw)!["content"]!.AsArray();
            var block = blocks.Last(x => (string?)x?["type"] == "mcp_tool_result");
            receipt = new JsonObject { ["id"] = block!["tool_use_id"]!.DeepClone(), ["type"] = "mcp_call", ["name"] = "cloudecodes_session",
                ["status"] = "completed", ["server_label"] = "cloudecodes", ["arguments"] = "{}", ["output"] = JsonNode.Parse((string)block["content"]!) };
        }
        var next = new JsonObject { ["model"] = "cloudecodes/agent", ["input"] = new JsonArray(receipt.DeepClone(), User("second")) };
        using var resumed = await host.PostAsync(Responses, next.ToJsonString(), CcKey);
        Assert.Contains("continued", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, r => r.Path == Cloude);
    }

    [Fact]
    public async Task CloudeCodes_nonzero_exit_is_not_a_success()
    {
        await using var host = await Start(r => r.Path switch
        {
            Cloude => FixtureHost.Json("""{"session":{"id":"session_test"}}"""),
            CloudeStream => Named(("1", "result.success", """{"ok":true}"""), ("2", "session.run.exit", """{"exitCode":1}""")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var rejected = await host.PostAsync(Responses, """{"model":"cloudecodes/agent","input":"first","cloudecodes":{"session_input":{"cancel":true}}}""", CcKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync(Responses, """{"model":"cloudecodes/agent","input":"first"}""", CcKey);
        Assert.Equal("failed", (string?)(await Body(response))["status"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddLatentStack().AddCloudeCodes().AddStreaikReferences(),
            additionalHttpClients: ["latentstack", "cloudecodes"]);

    private static HttpResponseMessage LatentCreated(FixtureHost.UpstreamRequest r)
    {
        Assert.Equal("Bearer " + LsKey.Item2, r.Headers["Authorization"]);
        Assert.Equal("task-1", r.Headers["Idempotency-Key"]);
        Assert.Equal("first", (string?)r.Body!["input"]);
        Assert.Equal(NativeModel, (string?)r.Body!["agent"]!["model"]);
        Assert.Equal(1, (int?)r.Body!["agent"]!["future"]![0]);
        return FixtureHost.Json("""{"id":"ags_test","status":"provisioning","last_seq":0}""", HttpStatusCode.Created);
    }

    private static HttpResponseMessage LatentInput(FixtureHost.UpstreamRequest r, string expected)
    {
        Assert.Equal("POST", r.Method);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), r.Body));
        return FixtureHost.Json("""{"accepted":true}""", HttpStatusCode.Accepted);
    }

    private static string L(int seq, string type, string data = "{}") => $$"""{"seq":{{seq}},"type":"{{type}}","data":{{data}}}""";
    private static HttpResponseMessage Named(params (string Id, string Type, string Data)[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(events.Select(e => $"id: {e.Id}\nevent: {e.Type}\ndata: {e.Data}\n\n")), Encoding.UTF8, "text/event-stream")
    };
    private static JsonObject User(string text) => new() { ["role"] = "user", ["content"] = text };
    private static JsonNode LatestReceipt(JsonNode response, string name) => response["output"]!.AsArray().Last(o => (string?)o?["name"] == name)!;
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static JsonNode[] Frames(string raw) => raw.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
}
