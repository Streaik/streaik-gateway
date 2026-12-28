using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.Hanzo;
using Streaik.Providers.MeshAPI;

namespace Streaik.Gateway.Tests;

public sealed class MeshApiHanzoM8tesTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string M8 = "/api/v2/", Agent = "m8tes/42", HanzoSecret = "fixture-hanzo-secret", M8Secret = "fixture-m8tes-secret";
    private const string Opaque = """{"nested":[false,null,9007199254740993]}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Keyed_discovery_preserves_model_fields_and_paginates_agents(bool meshArray)
    {
        const string meshData = """[{"id":"vendor/Model","name":"Mesh Model","brand":"vendor","context_length":8192},{"id":"inactive","active":false}]""";
        await using var host = await Start(request => request.Host switch
        {
            "api.meshapi.ai" => FixtureHost.Json(meshArray ? meshData : "{\"data\":" + meshData + "}"),
            "api.hanzo.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"}]}"""),
            _ when request.Path == M8 + "agents/?limit=100" => FixtureHost.Json("""{"data":[{"id":42,"name":"Analyst","created_at":"2024-01-01T00:00:00Z"}],"has_more":true}"""),
            _ when request.Path == M8 + "agents/?limit=100&starting_after=42" => FixtureHost.Json("""{"data":[{"id":42},{"id":57,"name":"Organizer"}],"has_more":false}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        var noKeys = await GatewayTests.Success(unconfigured);
        Assert.DoesNotContain("m8tes/42", noKeys);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("meshapi"), Key("hanzo"), Key("m8tes"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("vendor", (string?)models["meshapi/vendor/Model"]!["owned_by"]);
        Assert.Equal("Mesh Model", (string?)models["meshapi/vendor/Model"]!["name"]);
        Assert.Equal(8192, (int?)models["meshapi/vendor/Model"]!["context_window"]);
        Assert.DoesNotContain("meshapi/inactive", models.Keys);
        Assert.Equal("vendor", (string?)models["hanzo/vendor/Model"]!["owned_by"]);
        Assert.Equal("agent", (string?)models[Agent]!["tags"]![0]);
        Assert.Equal("Organizer", (string?)models["m8tes/57"]!["name"]);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + (request.Host == "api.meshapi.ai" ? Key("meshapi").Item2
            : request.Host == "api.hanzo.ai" ? HanzoSecret : M8Secret), request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("meshapi", Chat, Chat, false)]
    [InlineData("meshapi", Chat, Chat, true)]
    [InlineData("meshapi", Responses, Responses, false)]
    [InlineData("meshapi", Responses, Responses, true)]
    [InlineData("meshapi", Messages, Chat, false)]
    [InlineData("meshapi", Messages, Chat, true)]
    [InlineData("meshapi", Vercel, Chat, true)]
    [InlineData("hanzo", Chat, Chat, false)]
    [InlineData("hanzo", Chat, Chat, true)]
    [InlineData("hanzo", Responses, Chat, false)]
    [InlineData("hanzo", Responses, Chat, true)]
    [InlineData("hanzo", Messages, Chat, false)]
    [InlineData("hanzo", Messages, Chat, true)]
    [InlineData("hanzo", Vercel, Chat, true)]
    public async Task Text_protocols_preserve_native_fields(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start(request => upstream == Responses ? FixtureHost.Reply(request) : request.Stream
            ? FixtureHost.Sse("""{"id":"chat-port","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"role":"assistant","content":"port reply"},"finish_reason":null}],"future_response":{"nested":[false,null,9007199254740993]}}""",
                """{"id":"chat-port","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chat-port","object":"chat.completion","created":1,"model":"vendor/Model","choices":[{"index":0,"message":{"role":"assistant","content":"port reply"},"finish_reason":"stop"}],"future_response":{"nested":[false,null,9007199254740993]}}"""));
        var body = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var options = new JsonObject { ["native"] = JsonNode.Parse(Opaque), ["model"] = "wrong", ["stream"] = !stream, ["authorization"] = "wrong" };
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["do_not_forward"] = true } };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        if (upstream == Chat)
        {
            Assert.Contains("port reply", wire);
            Assert.Contains("future_response", wire);
            Assert.Contains("9007199254740993", wire);
        }
        else
        {
            Assert.Contains(stream ? "response.completed" : "completed", wire);
            Assert.Contains("future_response", wire);
            Assert.Contains("future_content", wire);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "meshapi" ? "api.meshapi.ai" : "api.hanzo.ai", sent.Host);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(options["native"], sent.Body["native"]));
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["do_not_forward"]);
    }

    [Fact]
    public async Task Hanzo_maps_decisions_and_keeps_raw_metadata_without_credentials()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"decision-model","answers":{"pass":{"type":"noul","noul":0.75},
            "pick":{"type":"choice","choice":"a","confidence":0.75,"probabilities":{"a":0.75,"b":0.25}},
            "rank":{"type":"score","score":0.5,"confidence":0.5,"probabilities":{"0":0.5,"1":0.5},"legend":{"0":"low","1":"high"}}},
            "usage":{"input_tokens":5,"output_tokens":2},"trace":{"nested":[false,null,9007199254740993]},"api_key":"fixture-hanzo-secret"}
            """));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"hanzo/decision-model","state":[{"type":"text","text":"evidence"}],"questions":{
            "pass":{"type":"boolean","instructions":"Decide","criteria":{"true":"pass","false":"fail"}},
            "pick":{"type":"choice","instructions":"Pick","criteria":{"a":"Alpha","b":"Beta"}},
            "rank":{"type":"score","instructions":"Score","criteria":["low","high"]}},"providerOptions":{"hanzo":{"trace":{"future":[null,false]}}}}
            """, Key("hanzo"));
        var result = await Body(response);
        Assert.Equal(0.75, (double?)result["answers"]!["pass"]!["probability"]);
        Assert.Equal("a", (string?)result["answers"]!["pick"]!["choice"]);
        Assert.Equal(0.5, (double?)result["answers"]!["rank"]!["score"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Opaque), result["providerMetadata"]!["hanzo"]!["trace"]));
        Assert.DoesNotContain(HanzoSecret, result.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/decisions", sent.Path);
        Assert.Equal("decision-model", (string?)sent.Body!["model"]);
        Assert.Equal("input_text", (string?)sent.Body["state"]![0]!["content"]![0]!["type"]);
        Assert.Equal("evidence", (string?)sent.Body["state"]![0]!["content"]![0]!["text"]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["pass"]!["type"]);
        Assert.Equal("[null,false]", sent.Body["trace"]!["future"]!.ToJsonString());
        using var unsupported = await host.PostAsync("/v1/decisions", """
            {"model":"hanzo/decision-model","input":"evidence","questions":[{"type":"predicate","name":"ok","instructions":"Is it ready?"}]}
            """, Key("hanzo"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Vercel, true)]
    public async Task M8tes_turns_expose_native_run_metadata_and_use_sse_only_when_requested(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            M8 + "runs" => FixtureHost.Json(Run(stream ? "running" : "completed")),
            M8 + "runs/run-1/stream" => M8Events(),
            M8 + "runs/run-1" => FixtureHost.Json(Run("completed")),
            M8 + "runs/run-1/outcome" => FixtureHost.Json("""{"trace":{"nested":[false,null,9007199254740993]}}"""),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" => FixtureHost.Json("""{"data":[{"sequence":1,"role":"assistant","content_blocks":[{"type":"text","text":"M8 reply"}]}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(route, Agent, stream);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"m8tes":{"future":{"nested":[false,null,9007199254740993]},"teammate_id":999,"stream":true,"authorization":"wrong"}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("m8tes"), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("M8 reply", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain(M8Secret, wire);
        var run = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(42, (int?)run.Body!["teammate_id"]);
        Assert.False((bool?)run.Body["stream"]);
        Assert.Null(run.Body["authorization"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Opaque), run.Body["future"]));
        Assert.Equal(stream, host.Requests.Any(request => request.Path.EndsWith("/stream", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task M8tes_protected_continuation_does_not_repeat_a_queued_reply_or_allow_cross_caller_replay()
    {
        await using var host = await Start(request => request.Path switch
        {
            M8 + "runs" => FixtureHost.Json(Run("completed")),
            M8 + "runs/run-1" => FixtureHost.Json(Run("completed")),
            M8 + "runs/run-1/outcome" => FixtureHost.Json("""{"summary":"Original output"}"""),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" => FixtureHost.Json("""{"data":[]}"""),
            M8 + "runs/run-1/messages?tail=true&limit=1" => FixtureHost.Json("""{"data":[{"sequence":3}]}"""),
            M8 + "runs/run-1/reply" => FixtureHost.Json("""{"id":"run-1","status":"running","delivery":"queued","queued_message_id":"queued-42","output":"Original output"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var initial = await host.PostAsync(Responses, """{"model":"m8tes/42","input":"first"}""", Key("m8tes"));
        var receipt = FindOutput(await Body(initial), "mcp_call");
        var continuation = new JsonObject { ["model"] = Agent, ["input"] = new JsonArray(receipt.DeepClone(), JsonNode.Parse("""{"role":"user","content":"second"}""")) };
        var before = host.Requests.Count;
        using var denied = await host.PostAsync(Responses, continuation.ToJsonString(), (Key("m8tes").Item1, "another-caller"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(before, host.Requests.Count);
        using var queued = await host.PostAsync(Responses, continuation.ToJsonString(), Key("m8tes"));
        var body = await Body(queued);
        Assert.Equal("queued", (string?)FindOutput(body, "mcp_call")["output"]!["status"]);
        Assert.DoesNotContain(body["output"]!.AsArray(), item => (string?)item?["type"] == "message");
        Assert.Single(host.Requests, request => request.Path.EndsWith("/outcome", StringComparison.Ordinal));
        Assert.Equal("second", (string?)Assert.Single(host.Requests, request => request.Path.EndsWith("/reply", StringComparison.Ordinal)).Body!["message"]);
    }

    [Fact]
    public async Task M8tes_supports_explicit_approval_and_never_acts_on_a_stale_permission()
    {
        var approved = false;
        await using var host = await Start(request => request.Path switch
        {
            M8 + "runs" or M8 + "runs/run-1" => FixtureHost.Json(Run(approved ? "completed" : "awaiting_approval")),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" or M8 + "runs/run-1/messages?tail=true&limit=1" => FixtureHost.Json("""{"data":[]}"""),
            M8 + "runs/run-1/outcome" => FixtureHost.Json("""{"summary":"ready"}"""),
            M8 + "runs/run-1/permissions" => FixtureHost.Json("""{"data":[{"request_id":"gate-1","status":"pending","tool_name":"example","tool_input":{"native":[null]}}]}"""),
            M8 + "runs/run-1/approve" => Accept(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var initial = await host.PostAsync(Responses, """{"model":"m8tes/42","input":"first"}""", Key("m8tes"));
        var first = await Body(initial);
        Assert.False(approved);
        var receipt = FindOutput(first, "mcp_call");
        var gate = FindOutput(first, "mcp_approval_request");
        var continuation = new JsonObject { ["model"] = Agent, ["streaik_mcp_approvals"] = first["metadata"]!["streaik_mcp_approvals"]!.DeepClone(),
            ["input"] = new JsonArray(receipt.DeepClone(), gate.DeepClone(),
            new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = "m8tes-approval-stale", ["approve"] = true }) };
        using var stale = await host.PostAsync(Responses, continuation.ToJsonString(), Key("m8tes"));
        Assert.Equal(HttpStatusCode.Forbidden, stale.StatusCode);
        Assert.False(approved);
        continuation["input"]![2]!["approval_request_id"] = gate["id"]!.DeepClone();
        using var continued = await host.PostAsync(Responses, continuation.ToJsonString(), Key("m8tes"));
        await GatewayTests.Success(continued);
        Assert.True(approved);

        HttpResponseMessage Accept(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("gate-1", (string?)request.Body!["request_id"]);
            Assert.Equal("allow", (string?)request.Body["decision"]);
            approved = true;
            return FixtureHost.Json("{}");
        }
    }

    [Fact]
    public async Task M8tes_saved_tasks_and_explicit_answers_use_native_scopes_and_endpoints()
    {
        var resumed = false;
        await using var host = await Start(request => request.Path switch
        {
            M8 + "tasks/task-one?user_id=team%20member" => FixtureHost.Json("""{"id":"task-one","teammate_id":42,"user_id":"team member"}"""),
            M8 + "tasks/task-one/runs" => FixtureHost.Json(Run("paused")),
            M8 + "runs/run-1?user_id=team%20member" => FixtureHost.Json(resumed
                ? """{"id":"run-1","status":"completed","teammate_id":42,"user_id":"team member","files":[]}"""
                : """{"id":"run-1","status":"paused","teammate_id":42,"user_id":"team member"}"""),
            M8 + "runs/run-1/outcome" => FixtureHost.Json("""{"summary":"done"}"""),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" or M8 + "runs/run-1/messages?tail=true&limit=1"
                or M8 + "runs/run-1/permissions" => FixtureHost.Json("""{"data":[]}"""),
            M8 + "runs/run-1/answer" => Answer(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync(Responses, """
            {"model":"m8tes/42","m8tes":{"task_id":"task-one","user_id":"team member","idempotency_key":"fixture-operation","schedule":{"native":[null]}}}
            """, Key("m8tes"));
        var first = await Body(start);
        Assert.Equal("incomplete", (string?)first["status"]);
        var task = Assert.Single(host.Requests, request => request.Path.EndsWith("/tasks/task-one/runs", StringComparison.Ordinal));
        Assert.Equal("fixture-operation", task.Headers["Idempotency-Key"]);
        Assert.Equal("team member", (string?)task.Body!["user_id"]);
        Assert.Equal("[null]", task.Body["schedule"]!["native"]!.ToJsonString());
        var continuation = new JsonObject { ["model"] = Agent, ["input"] = new JsonArray(FindOutput(first, "mcp_call").DeepClone()),
            ["m8tes"] = JsonNode.Parse("""{"answers":{"details":[false,null,9007199254740993]},"request_id":"prompt-1"}""") };
        using var continued = await host.PostAsync(Responses, continuation.ToJsonString(), Key("m8tes"));
        Assert.Equal("completed", (string?)(await Body(continued))["status"]);
        Assert.True(resumed);

        HttpResponseMessage Answer(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("prompt-1", (string?)request.Body!["request_id"]);
            Assert.Equal("[false,null,9007199254740993]", request.Body["answers"]!["details"]!.ToJsonString());
            resumed = true;
            return FixtureHost.Json("{}");
        }
    }

    [Fact]
    public async Task M8tes_vercel_replays_the_receipt_and_sends_only_an_explicit_permission_decision()
    {
        var denied = false;
        await using var host = await Start(request => request.Path switch
        {
            M8 + "runs" or M8 + "runs/run-1" => FixtureHost.Json(Run(denied ? "completed" : "awaiting_approval")),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" or M8 + "runs/run-1/messages?tail=true&limit=1" => FixtureHost.Json("""{"data":[]}"""),
            M8 + "runs/run-1/outcome" => FixtureHost.Json(denied ? """{"summary":"Denied the permission"}""" : "{}"),
            M8 + "runs/run-1/permissions" => FixtureHost.Json("""{"data":[{"request_id":"gate-2","status":"pending","tool_name":"example","tool_input":{"item":42}}]}"""),
            M8 + "runs/run-1/approve" => Deny(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        var request = GatewayTests.Request(Vercel, Agent, true);
        request["id"] = "m8tes-fixture-chat";
        using var start = await host.PostAsync(Vercel, request.ToJsonString(), Key("m8tes"));
        var wire = await GatewayTests.Success(start);
        var chunks = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var gate = Assert.Single(chunks, item => (string?)item["type"] == "tool-approval-request");
        var input = Assert.Single(chunks, item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], gate["toolCallId"]));
        var receipt = Assert.Single(chunks, item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("m8tes-run-") == true);
        Assert.False(denied);
        request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "presence", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "create_m8tes_run", ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(),
                ["output"] = receipt["output"]!.DeepClone(), ["resultProviderMetadata"] = receipt["providerMetadata"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = input["toolName"]!.DeepClone(), ["state"] = "approval-responded",
                ["providerExecuted"] = true, ["toolCallId"] = gate["toolCallId"]!.DeepClone(), ["input"] = input["input"]!.DeepClone(),
                ["toolMetadata"] = input["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = gate["approvalId"]!.DeepClone(), ["approved"] = false } }) });
        using var followup = await host.PostAsync(Vercel, request.ToJsonString(), Key("m8tes"));
        Assert.Contains("Denied the permission", await GatewayTests.Success(followup));
        Assert.True(denied);
        Assert.Single(host.Requests, call => call.Path == M8 + "runs/run-1/approve");

        HttpResponseMessage Deny(FixtureHost.UpstreamRequest call)
        {
            Assert.Equal("gate-2", (string?)call.Body!["request_id"]);
            Assert.Equal("deny", (string?)call.Body["decision"]);
            denied = true;
            return FixtureHost.Json("{}");
        }
    }

    [Fact]
    public async Task M8tes_uploads_inline_files_and_returns_structured_output_with_inline_artifacts()
    {
        await using var host = await Start(request => request.Path switch
        {
            M8 + "runs/with-files" => FixtureHost.Json("""
                {"id":"run-1","status":"completed","teammate_id":42,"output_data":{"summary":"structured reply"},"files":[{"name":"result.txt","more":[false,null]}]}
                """),
            M8 + "runs/run-1/outcome" => FixtureHost.Json("{}"),
            M8 + "runs/run-1/messages?after_sequence=0&limit=500" => FixtureHost.Json("""{"data":[{"sequence":1,"role":"assistant","content":"ignored plain text"}]}"""),
            M8 + "runs/run-1/files/result.txt/download" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("file output") },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"m8tes/42","input":[{"role":"user","content":[{"type":"input_text","text":"Summarize"},
              {"type":"input_file","filename":"source.txt","file_data":"data:text/plain;base64,aGVsbG8="}]}],
              "text":{"format":{"type":"json_schema","name":"summary","schema":{"type":"object","properties":{"summary":{"type":"string"}}}}}}
            """, Key("m8tes"));
        var body = await Body(response);
        Assert.Contains("structured reply", body["output"]!.ToJsonString());
        Assert.DoesNotContain("ignored plain text", body["output"]!.ToJsonString());
        var artifact = Assert.Single(body["output"]!.AsArray(), item => (string?)item?["name"] == "m8tes_run_file");
        Assert.Equal("ZmlsZSBvdXRwdXQ=", (string?)artifact!["output"]!["content"]![0]!["resource"]!["blob"]);
        Assert.Equal("[false,null]", artifact["output"]!["structuredContent"]!["more"]!.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.StartsWith("multipart/form-data;", sent.ContentType);
        Assert.Contains("name=payload", sent.RawBody);
        Assert.Contains("source.txt", sent.RawBody);
        Assert.Contains("hello", sent.RawBody);
        Assert.Contains("output_schema", sent.RawBody);
    }

    private static string Run(string status) => $$"""{"id":"run-1","teammate_id":42,"status":"{{status}}","files":[],"usage":{"input_tokens":3,"output_tokens":2},"api_key":"fixture-m8tes-secret"}""";

    private static HttpResponseMessage M8Events() => new(HttpStatusCode.OK) { Content = new StringContent("""
        event: content_block_delta
        data: {"type":"content_block_delta","sequence":1,"index":0,"delta":{"type":"text_delta","text":"M8 reply"}}

        event: done
        data: {"type":"done","sequence":1}

        """, System.Text.Encoding.UTF8, "text/event-stream") };

    private static (string, string) Key(string id) => ("X-" + id + "-Key", id switch { "hanzo" => HanzoSecret, "m8tes" => M8Secret, _ => "fixture-meshapi-secret" });
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static JsonNode FindOutput(JsonNode response, string type) => Assert.Single(response["output"]!.AsArray(), item => (string?)item?["type"] == type)!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond) => FixtureHost.StartAsync(respond,
        configure: services => services.AddMeshAPI().AddHanzo().AddM8tes().AddStreaikReferences(), additionalHttpClients: ["meshapi", "hanzo", "m8tes"]);
}
