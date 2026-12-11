using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public class OpenAIManagedAgentsTests
{
    private const string Model = "openai/agent/agent_saved";
    private const string Activity = "streaik_openai_agent_tool";
    private const string Tools = "streaik_openai_agent_tools";
    private const string Sessions = "/v1/agents/sessions";
    private const string Session = Sessions + "/sess_fixture";
    private const string Events = Session + "/events";
    private const string Initial = """{"type":"agent.session.created","session":{"id":"sess_fixture","environment":{"type":"none"},"metadata":{"custom":"opaque"}}}""";
    private const string Function = """{"type":"function_call","call_id":"call_lookup","turn_id":"turn_one","name":"lookup","arguments":{"query":"example"}}""";
    private const string Mcp = """{"type":"mcp_approval_request","request_id":"req_mcp","turn_id":"turn_one","request":{"type":"mcp_tool_call","server_label":"reports","name":"read","message":"Allow reading the quarterly report?","provider_extra":17}}""";
    private const string Sensitive = """{"type":"computer_use_approval_request","request_id":"req_sensitive","turn_id":"turn_one","request":{"type":"browser_authentication","fields":[{"id":"pwd","label":"Password","type":"password","value":"test-only-secret"}],"options":[]}}""";

    [Theory]
    [InlineData("/api/chat", true, true)]
    [InlineData("/api/chat", true, false)]
    [InlineData("/v1/responses", true, false)]
    [InlineData("/v1/chat/completions", false, true)]
    [InlineData("/v1/messages", false, false)]
    public async Task Inline_agent_starts_without_saved_definition_and_resumes(string route, bool stream, bool explicitModel)
    {
        const string model = "openai/gpt-fixture";
        await using var host = await StartAsync(r => r.Path switch
        {
            Sessions => FixtureHost.Sse(Initial, Turn("created", "turn_one"), TextDelta("turn_one", "initial reply"),
                TextDone("turn_one", "initial reply"), Turn("completed", "turn_one")),
            Session => FixtureHost.Json(SessionSnapshot("")),
            Events when r.Method == "GET" => FixtureHost.Sse(Turn("created", "turn_two"), TextDelta("turn_two", "continued reply"),
                TextDone("turn_two", "continued reply"), Turn("completed", "turn_two")),
            Events => FixtureHost.Json("{}", HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException(r.Path)
        });
        var request = Request(route, stream, User(route, "start"));
        request["model"] = model;
        request["tools"] = new JsonArray(Definition(route));
        var inline = (JsonObject)JsonNode.Parse("""{"agent":{"instructions":"Be concise.","reasoning":{"effort":"low"},"tools":[{"type":"web_search"}]},"environment":{"type":"none"}}""")!;
        if (explicitModel) inline["agent"]!["model"] = "gpt-explicit";
        var options = OptionsFor(route, request);
        foreach (var (name, value) in inline) options[name] = value?.DeepClone();

        var first = await Post(host, route, request, stream);
        Assert.Contains("initial reply", Wire(first));
        var handoff = Handoff(route, stream, first);
        var create = Assert.Single(host.Requests);
        Assert.Equal(Sessions, create.Path);
        Assert.Equal("agents=v1", create.Headers["OpenAI-Beta"]);
        var body = create.Body!.AsObject();
        Assert.False(body.ContainsKey("agent_id"));
        Assert.Equal(explicitModel ? "gpt-explicit" : "gpt-fixture", (string?)body["agent"]!["model"]);
        Assert.Equal("Be concise.", (string?)body["agent"]!["instructions"]);
        Assert.Equal("low", (string?)body["agent"]!["reasoning"]!["effort"]);
        Assert.Equal("web_search", (string?)body["agent"]!["tools"]![0]!["type"]);
        Assert.Equal("lookup", (string?)body["agent"]!["tools"]![1]!["name"]);
        Assert.Equal("none", (string?)body["environment"]!["type"]);

        var token = (string)handoff["output"]!["session_reference"]!;
        var next = Request(route, stream, User(route, "continue"));
        next["model"] = model;
        AddReference(route, next, token);
        var followUp = await Post(host, route, next, stream);
        Assert.Contains("continued reply", Wire(followUp));
        Assert.DoesNotContain("create_openai_agent_session", Wire(followUp));
        Assert.Equal(new[] { Sessions, Session, Events, Events }, host.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/messages", false)]
    public async Task Empty_inline_agent_uses_selected_model_without_reading_retired_wrapper(string route, bool stream)
    {
        await using var host = await StartAsync(r => r.Path == Sessions
            ? FixtureHost.Sse(Initial, Turn("created", "turn_one"), Turn("completed", "turn_one"))
            : throw new InvalidOperationException(r.Path));
        var request = Request(route, stream, User(route, "start"));
        request["model"] = "openai/gpt-fixture";
        var options = OptionsFor(route, request);
        options["agent"] = new JsonObject();
        options[route == "/api/chat" ? "managed_agents" : "streaik_openai_managed_agents"] =
            JsonNode.Parse("""{"agent":{"model":"ignored"},"environment":{"type":"openai_hosted"},"session_reference":"ignored"}""");

        await Post(host, route, request, stream);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal("gpt-fixture", (string?)body["agent"]!["model"]);
        Assert.Equal("none", (string?)body["environment"]!["type"]);
    }

    [Fact]
    public async Task Invalid_inline_configuration_is_rejected_before_contacting_openai()
    {
        await using var host = await StartAsync(r => throw new InvalidOperationException(r.Path));
        var request = Request("/api/chat", true, User("/api/chat", "start"));
        request["model"] = "openai/gpt-fixture";
        request["providerMetadata"] = JsonNode.Parse("""{"openai":{"agent":true}}""");
        using var response = await host.PostAsync("/api/chat", request.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_discovery_keeps_standard_models_and_preserves_agent_slug(bool denied)
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/agents?order=desc&limit=100" when denied => FixtureHost.Json("{}", HttpStatusCode.Forbidden),
            "/v1/agents?order=desc&limit=100" => FixtureHost.Json("""{"data":[{"id":"agent_saved","name":"Saved Agent","created_at":17}],"has_more":true,"last_id":"a/b +"}"""),
            "/v1/agents?order=desc&limit=100&after=a%2Fb%20%2B" => FixtureHost.Json("""{"data":[{"id":"agent_other"},{"id":"agent_saved"}],"has_more":false}"""),
            _ => FixtureHost.Reply(r)
        });
        var data = (await host.Client.GetFromJsonAsync<JsonNode>("/v1/models"))!["data"]!.AsArray();
        var standard = Assert.Single(data, n => (string?)n!["id"] == "openai/vendor/Model")!;
        Assert.False(standard["tags"]?.AsArray().Any(tag => (string?)tag == "steering") ?? false);
        if (denied) Assert.DoesNotContain(data, n => (string?)n!["id"] == Model);
        else
        {
            var agent = Assert.Single(data, n => (string?)n!["id"] == Model)!;
            Assert.Equal("language", (string?)agent["type"]);
            Assert.Equal("agent", (string?)agent["tags"]![0]);
            Assert.Contains(agent["tags"]!.AsArray(), tag => (string?)tag == "steering");
            Assert.Equal("Saved Agent", (string?)agent["name"]);
            Assert.Contains(data, n => (string?)n!["id"] == "openai/agent/agent_other");
        }
        Assert.All(host.Requests.Where(r => r.Path.StartsWith("/v1/agents", StringComparison.Ordinal)), r =>
        {
            Assert.Equal("agents=v1", r.Headers["OpenAI-Beta"]);
            Assert.Equal("proj_fixture", r.Headers["OpenAI-Project"]);
            Assert.Equal("Bearer fixture-key", r.Headers["Authorization"]);
        });
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/responses")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    public async Task Steers_through_the_existing_chat_route_without_opening_another_stream(string route)
    {
        var status = "idle";
        await using var host = await StartAsync(r => r.Path switch
        {
            Sessions => FixtureHost.Sse(Initial, Turn("created", "turn_one"), Turn("completed", "turn_one")),
            Session => FixtureHost.Json($$"""{"id":"sess_fixture","status":"{{status}}"}"""),
            Events when r.Method == "POST" => FixtureHost.Json("{}", HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException(r.Path)
        });
        var start = await Post(host, route, Request(route, true, User(route, "start")), true);
        var token = (string)Handoff(route, true, start)["output"]!["session_reference"]!;
        var id = Guid.NewGuid();
        var request = Request(route, false);
        AddReference(route, request, token);
        var options = OptionsFor(route, request);
        options["session_input"] = new JsonObject { ["text"] = "Focus on the summary", ["submission_id"] = id.ToString() };

        async Task<bool> SendAsync()
        {
            using var response = await host.Client.PostAsJsonAsync(route, request);
            response.EnsureSuccessStatusCode();
            return (bool)(await response.Content.ReadFromJsonAsync<JsonNode>())!["accepted"]!;
        }

        Assert.False(await SendAsync());
        Assert.DoesNotContain(host.Requests, r => r.Path == Events);
        status = "in_progress";
        Assert.True(await SendAsync());
        var posted = Assert.Single(host.Requests, r => r.Path == Events);
        Assert.Equal("POST", posted.Method);
        Assert.Equal(id.ToString("N"), posted.Headers["Idempotency-Key"]);
        var message = Assert.Single(posted.Body!["events"]!.AsArray())!;
        Assert.Equal("agent.session.input.message", (string?)message["type"]);
        Assert.Equal("Focus on the summary", (string?)message["input"]![0]!["content"]![0]!["text"]);

        options["session_reference"] = "tampered";
        using var rejected = await host.Client.PostAsJsonAsync(route, request);
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count(r => r.Path == Session));
        Assert.Single(host.Requests, r => r.Path == Events);
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    public async Task Session_and_client_functions_round_trip_through_protocol_history(string route, bool stream)
    {
        var action = Function;
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/agents?order=desc&limit=100" => FixtureHost.Json("""{"data":[{"id":"agent_saved","tools":[{"type":"web_search"}]}]}"""),
            Sessions => FixtureHost.Sse(Initial, Turn("created", "turn_one"), Pending(Function)),
            Session => FixtureHost.Json(SessionSnapshot(action)),
            Events when r.Method == "GET" && action.Length > 0 => FixtureHost.Sse(Pending(Function), Turn("in_progress", "turn_one"),
                TextDelta("turn_one", "works"), TextDone("turn_one", "works"), Turn("completed", "turn_one")),
            Events when r.Method == "GET" => FixtureHost.Sse(Turn("completed", "turn_one"), Turn("created", "turn_two"),
                Pending(Function), TextDelta("turn_one", "stale"), TextDelta("turn_two", "next"), TextDone("turn_two", "next"), Turn("completed", "turn_two")),
            Events => FixtureHost.Json("{}", HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException(r.Path)
        });
        var first = Request(route, stream, User(route, "first"));
        first["tools"] = new JsonArray(Definition(route));
        var start = await Post(host, route, first, stream);
        var handoff = Handoff(route, stream, start);
        Assert.Equal("opaque", (string?)handoff["output"]!["metadata"]!["custom"]);
        Assert.Equal("sess_fixture", (string?)handoff["output"]!["session_id"]);
        Assert.Contains("call_lookup", Wire(start));

        var replay = AsHistory(route, handoff);
        JsonNode[] result;
        if (route == "/api/chat")
        {
            var tool = Assert.Single(start, p => (string?)p["type"] == "tool-input-available" && (string?)p["toolName"] == "lookup");
            replay["parts"]!.AsArray().Add(Answer(start, tool, JsonValue.Create("answer")!));
            result = [replay];
        }
        else result = [replay, Result(route, "call_lookup", JsonValue.Create("answer")!)];
        var resumed = await Post(host, route, Request(route, stream, [User(route, "first"), .. result]), stream);
        Assert.Contains("works", Wire(resumed));
        Assert.DoesNotContain("create_openai_agent_session", Wire(resumed));

        action = "";
        var next = await Post(host, route, Request(route, stream, User(route, "first"), AsHistory(route, handoff), User(route, "new task")), stream);
        Assert.Contains("next", Wire(next));
        Assert.DoesNotContain("stale", Wire(next));
        if (route == "/v1/responses" && stream)
        {
            Assert.Single(next, p => (string?)p["type"] == "response.output_text.delta");
            var final = Assert.Single(next, p => (string?)p["type"] == "response.completed")["response"]!;
            Assert.Equal("next", (string?)final["output"]![0]!["content"]![0]!["text"]);
            Assert.Equal(2, (int?)final["usage"]!["output_tokens_details"]!["reasoning_tokens"]);
        }
        var create = Assert.Single(host.Requests, r => r.Path == Sessions).Body!;
        Assert.Equal("agent_saved", (string?)create["agent_id"]);
        Assert.Equal("first", (string?)create["input"]![0]!["content"]![0]!["text"]);
        Assert.Equal("web_search", (string?)create["agent"]!["tools"]![0]!["type"]);
        var requests = host.Requests.Where(r => r.Path == Events).ToArray();
        Assert.Equal(new[] { "GET", "POST", "GET", "POST" }, requests.Select(r => r.Method));
        Assert.NotEmpty(requests[1].Headers["Idempotency-Key"]);
        var toolEvent = Assert.Single(requests[1].Body!["events"]!.AsArray())!;
        Assert.Equal("agent.session.input.tool_result", (string?)toolEvent["type"]);
        Assert.Equal("turn_one", (string?)toolEvent["turn_id"]);
        Assert.Equal("answer", (string?)toolEvent["output"]);
        Assert.Equal("new task", (string?)requests[3].Body!["events"]![0]!["input"]![0]!["content"]![0]!["text"]);
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/responses", false)]
    public async Task Elicitation_is_relayed_and_only_its_live_pending_action_is_resolved(string route, bool stream)
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            Sessions => FixtureHost.Sse(Initial, Turn("created", "turn_one"), Pending(Mcp)),
            Session => FixtureHost.Json(SessionSnapshot(Mcp)),
            Events when r.Method == "GET" => FixtureHost.Sse(Pending(Mcp), Turn("completed", "turn_one")),
            Events => FixtureHost.Json("{}", HttpStatusCode.Accepted),
            _ => throw new InvalidOperationException(r.Path)
        });
        var initial = await Post(host, route, Request(route, stream, User(route, "read")), stream);
        Assert.Contains("ai_input_required", Wire(initial));
        Assert.Contains("requestedSchema", Wire(initial));
        Assert.Contains("provider_extra", Wire(initial));
        var answer = JsonNode.Parse("""{"action":"accept","content":{"decision":"deny"}}""")!;
        var newResult = Result(route, "call_openai_agent_input_req_mcp", answer);
        if (route == "/api/chat")
        {
            var tool = initial.Single(p => (string?)p["toolName"] == "ai_input_required");
            newResult = new JsonObject { ["id"] = "answer", ["role"] = "assistant", ["parts"] = new JsonArray(Answer(initial, tool, answer)) };
        }
        var followup = Request(route, stream, newResult);
        AddReference(route, followup, (string)Handoff(route, stream, initial)["output"]!["session_reference"]!);
        await Post(host, route, followup, stream);
        var sent = Assert.Single(host.Requests, r => r.Path == Events && r.Method == "POST").Body!["events"]![0]!;
        Assert.Equal("agent.session.input.mcp_approval_request_result", (string?)sent["type"]);
        Assert.Equal("req_mcp", (string?)sent["request_id"]);
        Assert.Equal("deny", (string?)sent["response"]!["decision"]);
    }

    [Fact]
    public async Task Sensitive_fields_are_not_rendered_and_submitting_them_cannot_reach_openai()
    {
        const string route = "/v1/responses";
        await using var host = await StartAsync(r => r.Path switch
        {
            Sessions => FixtureHost.Sse(Initial, Turn("created", "turn_one"), Pending(Sensitive)),
            Session => FixtureHost.Json(SessionSnapshot(Sensitive)),
            _ => throw new InvalidOperationException(r.Path)
        });
        var initial = await Post(host, route, Request(route, false, User(route, "ask for input")), false);
        Assert.Contains("ai_input_required", Wire(initial));
        Assert.DoesNotContain("test-only-secret", Wire(initial));
        Assert.DoesNotContain("Password", Wire(initial));
        var token = (string)Handoff(route, false, initial)["output"]!["session_reference"]!;
        var result = Result(route, "call_openai_agent_input_req_sensitive", JsonNode.Parse("""{"action":"accept","content":{"pwd":"test-only-answer"}}""")!);
        var followup = Request(route, false, result);
        AddReference(route, followup, token);
        using var response = await host.PostAsync(route, followup.ToJsonString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain("test-only-answer", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(host.Requests, r => r.Path == Events);
    }

    [Theory]
    [InlineData("tamper")]
    [InlineData("project")]
    [InlineData("credential")]
    [InlineData("agent")]
    public async Task Protects_session_reference_before_contacting_openai(string change)
    {
        const string route = "/v1/responses";
        await using var host = await StartAsync(r => r.Path == Sessions
            ? FixtureHost.Sse(Initial, Turn("created", "turn_one"), Turn("completed", "turn_one")) : throw new InvalidOperationException(r.Path));
        var initial = await Post(host, route, Request(route, false, User(route, "first")), false);
        var token = (string)Handoff(route, false, initial)["output"]!["session_reference"]!;
        var request = Request(route, false, User(route, "second"));
        AddReference(route, request, change == "tamper" ? "invalid" : token);
        if (change == "agent") request["model"] = "openai/agent/agent_other";
        if (change == "project") ReplaceHeader("OpenAI-Project", "proj_other");
        if (change == "credential") ReplaceHeader("x-openai-key", "other-key");
        using var response = await host.PostAsync(route, request.ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Single(host.Requests);

        void ReplaceHeader(string name, string value)
        {
            host.Client.DefaultRequestHeaders.Remove(name);
            host.Client.DefaultRequestHeaders.Add(name, value);
        }
    }

    private static async Task<FixtureHost> StartAsync(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
    {
        var host = await FixtureHost.StartAsync(reply, configure: services =>
        {
            services.AddStreaikReferences();
            services.AddSingleton(new ToolApprovalSigner("test-only-openai-agent-approval-key"));
        });
        host.Client.DefaultRequestHeaders.Add("x-openai-key", "fixture-key");
        host.Client.DefaultRequestHeaders.Add("OpenAI-Project", "proj_fixture");
        return host;
    }

    private static string SessionSnapshot(string action) => $$"""{"id":"sess_fixture","status":"{{(action.Length == 0 ? "idle" : "requires_action")}}","required_actions":[{{action}}]}""";
    private static string Pending(string action) => $$"""{"type":"agent.session.requires_action","session":{{SessionSnapshot(action)}}}""";
    private static string Turn(string evt, string id) => JsonSerializer.Serialize(new
    {
        type = "agent.session.turn." + evt, session_id = "sess_fixture", turn_id = id, turn = new { id, subagent_id = (string?)null },
        usage = new { input_tokens = 7, output_tokens = 3, total_tokens = 10, input_tokens_details = new { cached_tokens = 1 }, output_tokens_details = new { reasoning_tokens = 2 } }
    });
    private static string TextDelta(string id, string text) => $$"""{"type":"agent.session.turn.output_text.delta","session_id":"sess_fixture","turn_id":"{{id}}","item_id":"msg_{{id}}","content_index":0,"delta":"{{text}}"}""";
    private static string TextDone(string id, string text) => $$"""{"type":"agent.session.turn.output_text.done","session_id":"sess_fixture","turn_id":"{{id}}","item_id":"msg_{{id}}","content_index":0,"text":"{{text}}"}""";

    private static JsonObject Request(string route, bool stream, params JsonNode[] history) => new()
    {
        ["model"] = Model, ["stream"] = stream, [route == "/v1/responses" ? "input" : "messages"] = new JsonArray(history), ["max_tokens"] = 200
    };
    private static JsonNode User(string route, string text) => route == "/api/chat"
        ? new JsonObject { ["id"] = Guid.NewGuid().ToString("N"), ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
        : new JsonObject { ["role"] = "user", ["content"] = text };
    private static JsonNode Definition(string route) => JsonNode.Parse(route switch
    {
        "/api/chat" => """{"name":"lookup","inputSchema":{"type":"object"}}""",
        "/v1/messages" => """{"name":"lookup","input_schema":{"type":"object"}}""",
        "/v1/chat/completions" => """{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}""",
        _ => """{"type":"function","name":"lookup","parameters":{"type":"object"}}"""
    })!;
    private static JsonNode Result(string route, string id, JsonNode output)
    {
        var value = output is JsonValue ? output.GetValue<string>() : output.ToJsonString();
        return route switch
        {
            "/v1/responses" => new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = value },
            "/v1/messages" => new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = value }) },
            _ => new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = value }
        };
    }
    private static JsonObject Answer(JsonNode[] frames, JsonNode tool, JsonNode answer)
    {
        var approval = Assert.Single(frames, p => (string?)p["type"] == "tool-approval-request" && (string?)p["toolCallId"] == (string?)tool["toolCallId"]);
        return new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = tool["toolName"]!.DeepClone(), ["toolCallId"] = tool["toolCallId"]!.DeepClone(),
            ["input"] = tool["input"]!.DeepClone(), ["output"] = answer.DeepClone(), ["state"] = "output-available", ["providerExecuted"] = false,
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["signature"] = approval["signature"]!.DeepClone(), ["approved"] = true } };
    }
    private static void AddReference(string route, JsonObject request, string token)
        => OptionsFor(route, request)["session_reference"] = token;

    private static JsonObject OptionsFor(string route, JsonObject request)
    {
        if (route != "/api/chat") return request;
        if (request["providerMetadata"]?["openai"] is JsonObject options) return options;
        options = new();
        request["providerMetadata"] = new JsonObject { ["openai"] = options };
        return options;
    }

    private static JsonNode Handoff(string route, bool stream, JsonNode[] parts)
    {
        if (route == "/api/chat")
        {
            var create = Assert.Single(parts, p => (string?)p["toolName"] == "create_openai_agent_session");
            var done = Assert.Single(parts, p => (string?)p["type"] == "tool-output-available" && (string?)p["toolCallId"] == (string?)create["toolCallId"]);
            return new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = create["toolName"]!.DeepClone(), ["toolCallId"] = create["toolCallId"]!.DeepClone(),
                ["input"] = create["input"]!.DeepClone(), ["output"] = done["output"]!.DeepClone(), ["state"] = "output-available", ["providerExecuted"] = true };
        }
        return (route, stream) switch
        {
            ("/v1/responses", true) => Assert.Single(parts, p => (string?)p["type"] == "response.output_item.done" && (string?)p["item"]?["type"] == Activity)["item"]!,
            ("/v1/responses", false) => parts[0]["output"]![0]!,
            ("/v1/messages", true) => Assert.Single(parts, p => (string?)p["content_block"]?["type"] == Activity)["content_block"]!,
            ("/v1/messages", false) => parts[0]["content"]![0]!,
            (_, true) => Assert.Single(parts, p => p["choices"]?[0]?["delta"]?[Tools] is not null)["choices"]![0]!["delta"]![Tools]![0]!,
            _ => parts[0]["choices"]![0]!["message"]![Tools]![0]!
        };
    }
    private static JsonNode AsHistory(string route, JsonNode activity) => route switch
    {
        "/v1/responses" => activity.DeepClone(),
        "/api/chat" => new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(activity.DeepClone()) },
        "/v1/messages" => new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(activity.DeepClone()) },
        _ => new JsonObject { ["role"] = "assistant", ["content"] = "", [Tools] = new JsonArray(activity.DeepClone()) }
    };
    private static async Task<JsonNode[]> Post(FixtureHost host, string route, JsonObject request, bool stream)
    {
        using var response = await host.PostAsync(route, request.ToJsonString());
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return stream ? body.Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal) && l != "data: [DONE]")
            .Select(l => JsonNode.Parse(l[6..])!).ToArray() : [JsonNode.Parse(body)!];
    }
    private static string Wire(IEnumerable<JsonNode> parts) => string.Join('\n', parts.Select(p => p.ToJsonString()));
}
