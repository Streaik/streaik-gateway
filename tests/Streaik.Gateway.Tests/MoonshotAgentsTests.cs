using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class MoonshotAgentsTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Agent = "moonshot/agent/project/desk", Sessions = "/v1/sessions", Session = Sessions + "/opaque-session";
    private const string Environments = "/v1/environments?official_only=true", Events = Session + "/events";
    private const string Tail = Events + "/stream?cursor=now";
    private static readonly (string, string) Key = ("x-moonshot-key", "moonshot-fixture");

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData(Chat, Chat, true)]
    [InlineData(Responses, Responses, false)]
    [InlineData(Responses, Responses, true)]
    [InlineData(Messages, "/anthropic/v1/messages", false)]
    [InlineData(Messages, "/anthropic/v1/messages", true)]
    [InlineData(Web, Responses, true)]
    public async Task Regular_models_use_the_documented_native_route(string route, string upstream, bool streaming)
    {
        await using var host = await FixtureHost.StartAsync(r =>
        {
            Assert.Equal("api.moonshot.ai", r.Host);
            Assert.Equal(upstream, r.Path);
            Assert.Equal("Bearer moonshot-fixture", r.Headers["Authorization"]);
            Assert.Equal("kimi-fixture", (string?)r.Body!["model"]);
            Assert.Equal(streaming, r.Stream);
            Assert.False(r.Headers.ContainsKey("kimi-api-version"));
            Assert.False(r.Headers.ContainsKey("x-moonshot-key"));
            Assert.Equal(7, (int?)r.Body["future"]!["n"]);
            if (route == Messages) Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
            return FixtureHost.Reply(route == Messages ? r with { Path = Messages } : r);
        }, moonshotJinaBlackForestLabs: true);
        var body = Request(route, "moonshot/kimi-fixture", streaming);
        var options = JsonNode.Parse("""{"future":{"n":7},"model":"wrong","stream":false}""")!;
        if (route == Web) body["providerMetadata"] = new JsonObject { ["moonshot"] = options };
        else body["moonshot"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Discovery_paginates_scopes_by_key_and_preserves_ordinary_models_on_agent_denial()
    {
        await using var host = await FixtureHost.StartAsync(r => r.Host != "api.moonshot.ai" ? FixtureHost.Reply(r) : r.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"kimi-fixture"}]}"""),
            "/v1/agents" when r.Headers["Authorization"] == "Bearer restricted" => FixtureHost.Json("{}", HttpStatusCode.Forbidden),
            "/v1/agents" => Versioned(r, FixtureHost.Json("""{"items":[{"id":"project/desk","name":"Desk","description":"A test agent","created_at":"2026-12-01T00:00:00Z"}],"next_page_token":"opaque +/"}""")),
            "/v1/agents?page_token=opaque%20%2B%2F" => Versioned(r, FixtureHost.Json("""{"items":[{"id":"project/desk","name":"Duplicate"},{"id":"other","name":"Other"},{"id":"archived","archived_at":"2026-12-01T00:00:00Z"}]}""")),
            _ => throw new InvalidOperationException(r.Path)
        }, moonshotJinaBlackForestLabs: true);
        using var first = await host.GetAsync("/v1/models", Key);
        var models = (JsonNode.Parse(await GatewayTests.Success(first))!["data"]!.AsArray());
        var desk = Assert.Single(models, m => (string?)m?["id"] == Agent)!;
        Assert.Equal("Desk", (string?)desk["name"]);
        Assert.Contains(desk["tags"]!.AsArray(), tag => (string?)tag == "steering");
        Assert.Contains(models, m => (string?)m?["id"] == "moonshot/agent/other");
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "moonshot/agent/archived");
        using var second = await host.GetAsync("/v1/models", (Key.Item1, "restricted"));
        var restricted = await GatewayTests.Success(second);
        Assert.Contains("moonshot/kimi-fixture", restricted);
        Assert.DoesNotContain("moonshot/agent/", restricted);
    }

    [Theory]
    [InlineData(Chat, false, "chat.completion")]
    [InlineData(Chat, true, "chat.completion.chunk")]
    [InlineData(Messages, false, "end_turn")]
    [InlineData(Messages, true, "message_stop")]
    [InlineData(Responses, false, "output_text")]
    [InlineData(Responses, true, "response.completed")]
    [InlineData(Web, true, "tool-output-available")]
    public async Task Agent_turn_uses_versioned_sessions_and_ignores_other_turns_and_child_text(string route, bool streaming, string marker)
    {
        var fixture = SuccessTurn(streaming, false);
        await using var host = await FixtureHost.StartAsync(fixture, moonshotJinaBlackForestLabs: true);
        using var response = await host.PostAsync(route, Request(route, Agent, streaming).ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(marker, wire);
        Assert.Contains("session_reference", wire);
        Assert.Contains("opaque-session", wire);
        Assert.Contains("answer", wire);
        Assert.DoesNotContain("stale output", wire);
        Assert.DoesNotContain("child draft", wire);
        if (route == Web) Assert.Single(Frames(wire), n => (string?)n["type"] == "text-delta" && (string?)n["delta"] == "answer");
        Assert.Equal([Environments, Environments + "&page_token=next", Sessions, Tail + (streaming ? "&include_deltas=true" : ""), Events],
            host.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task Continuation_survives_a_new_gateway_and_rejects_changed_binding_before_upstream()
    {
        var protection = new EphemeralDataProtectionProvider();
        Action<IServiceCollection> configure = services => services.AddSingleton<IDataProtectionProvider>(protection);
        JsonNode sessionTool;
        await using (var first = await FixtureHost.StartAsync(SuccessTurn(true, false), configure: configure, moonshotJinaBlackForestLabs: true))
        {
            using var reply = await first.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
            sessionTool = Assert.Single(Frames(await GatewayTests.Success(reply)), frame => (string?)frame["type"] == "tool-output-available")["output"]!.DeepClone();
        }
        var body = Request(Web, Agent, true);
        var history = (JsonArray)body["messages"]!;
        history.Insert(0, JsonNode.Parse("""{"id":"first","role":"user","parts":[{"type":"text","text":"do not replay"}]}"""));
        history.Insert(1, new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "kimi_agent_session", ["toolCallId"] = "saved", ["state"] = "output-available",
            ["providerExecuted"] = true, ["output"] = sessionTool
        }) });
        await using var second = await FixtureHost.StartAsync(SuccessTurn(true, true), configure: configure, moonshotJinaBlackForestLabs: true);
        using var wrong = await second.PostAsync(Web, body.ToJsonString(), (Key.Item1, "not-the-original-key"));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        Options(body, Web)["environment_id"] = "not-the-original-environment";
        using var conflict = await second.PostAsync(Web, body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.NotFound, conflict.StatusCode);
        Assert.Empty(second.Requests);
        Options(body, Web).Remove("environment_id");
        using var result = await second.PostAsync(Web, body.ToJsonString(), Key);
        var finish = Assert.Single(Frames(await GatewayTests.Success(result)), n => (string?)n["type"] == "finish");
        Assert.Equal(3, (int?)finish["messageMetadata"]?["usage"]?["promptTokens"]);
        Assert.Equal([Session, Tail + "&include_deltas=true", Events], second.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task Ambiguous_environment_never_creates_a_session_without_an_override()
    {
        var stream = SuccessTurn(false, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Environments => FixtureHost.Json("""{"items":[{"id":"cloud","scope":"official","config":{"type":"cloud"},"build_status":"ready"},{"id":"other","scope":"official","config":{"type":"cloud"},"build_status":"ready"}]}"""),
            "/v1/environments/cloud" => Versioned(r, FixtureHost.Json("""{"id":"cloud","scope":"project","config":{"type":"cloud"},"build_status":"ready"}""")),
            _ => stream(r)
        }, moonshotJinaBlackForestLabs: true);
        var body = Request(Responses, Agent, false);
        using var ambiguous = await host.PostAsync(Responses, body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, ambiguous.StatusCode);
        Assert.Single(host.Requests);
        Options(body, Responses)["environment_id"] = "cloud";
        using var chosen = await host.PostAsync(Responses, body.ToJsonString(), Key);
        Assert.Contains("answer", await GatewayTests.Success(chosen));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requires_action_uses_the_protected_event_id_and_never_runs_tools_in_the_gateway(bool custom)
    {
        var setup = SuccessTurn(true, false);
        const string baseStream = Tail + "&include_deltas=true";
        var sent = 0;
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            baseStream when sent == 0 => Sse(Control(), Echo(), custom
                ? Event("15", "approval-event", "agent.custom_tool_use", """{"name":"lookup","input":{"number":1}}""")
                : Event("15", "approval-event", "agent.tool_use", """{"evaluated_permission":"always_ask","tool_use":{"id":"not-the-event-id","name":"lookup","input":{"number":1}}}"""),
                Event("16", "pause", "session.status", """{"status":"idle","stop_reason":{"type":"requires_action","event_ids":["approval-event"]}}""")),
            baseStream => Sse(Control(), Event("17", "reply-echo", custom ? "user.custom_tool_result" : "user.tool_confirmation", """{"event_id":"approval-event"}"""),
                Event("18", "t", "agent.message", """{"content":[{"type":"text","text":"resumed"}]}"""), End()),
            Session => SessionJson(),
            Events when sent++ > 0 => ReplyToTool(r, custom),
            _ => setup(r)
        }, moonshotJinaBlackForestLabs: true);
        using var first = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        GatewayTests.AssertNoCustomDataParts(wire);
        var frames = Frames(wire);
        var session = Assert.Single(frames, n => (string?)n["type"] == "tool-output-available")["output"]!["session_reference"]!.GetValue<string>();
        const string actionPrefix = "kimi_action_";
        var tool = Assert.Single(frames, n => (string?)n["type"] == "tool-input-available" && (string?)n["toolName"] == "lookup");
        string action;
        if (custom)
        {
            action = tool["providerMetadata"]!["moonshot"]!["action_reference"]!.GetValue<string>();
            Assert.Equal(actionPrefix + action, (string?)tool["toolCallId"]);
        }
        else
        {
            var approval = Assert.Single(frames, n => (string?)n["type"] == "tool-approval-request");
            Assert.Equal((string?)tool["toolCallId"], (string?)approval["toolCallId"]);
            var approvalId = approval["approvalId"]!.GetValue<string>();
            Assert.StartsWith(actionPrefix, approvalId);
            action = approvalId[actionPrefix.Length..];
        }
        Assert.Equal(1, sent);
        var body = Request(Web, Agent, true);
        body["messages"] = new JsonArray();
        var options = Options(body, Web);
        options["session_reference"] = session;
        var decision = new JsonObject { ["action_reference"] = action + "forged", [custom ? "content" : "result"] = custom ? "found" : "deny" };
        options["actions"] = new JsonArray(decision);
        using var invalid = await host.PostAsync(Web, body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(1, sent);
        decision["action_reference"] = action;
        using var next = await host.PostAsync(Web, body.ToJsonString(), Key);
        Assert.Contains("resumed", await GatewayTests.Success(next));
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task A_dropped_stream_resumes_at_the_sse_cursor_without_resubmitting_or_repeating_text()
    {
        var fixture = SuccessTurn(true, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Tail + "&include_deltas=true" => Sse(Control(), Echo(), Event("123", "different-resource-id", "agent.delta", """{"kind":"text","delta":"ans"}""")),
            Events + "/stream?cursor=123&include_deltas=true" => Sse(Event("123", "different-resource-id", "agent.delta", """{"kind":"text","delta":"ans"}"""),
                Event("124", "completed", "agent.message", """{"content":[{"type":"text","text":"answer"}]}"""), End()),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var response = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Equal("answer", string.Concat(frames.Where(n => (string?)n["type"] == "text-delta").Select(n => (string?)n["delta"])));
        Assert.Single(host.Requests, r => r.Path == Events);
    }

    [Fact]
    public async Task Responses_function_result_replays_using_its_protected_call_id()
    {
        var fixture = SuccessTurn(false, false);
        var sent = 0;
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Tail when sent == 0 => Sse(Control(), Echo(), Event("5", "approval-event", "agent.custom_tool_use", """{"name":"lookup","input":{}}"""),
                Event("6", "pause", "session.status", """{"status":"idle","stop_reason":{"type":"requires_action","event_ids":["approval-event"]}}""")),
            Tail => Sse(Control(), Event("17", "reply-echo", "user.custom_tool_result", """{"event_id":"approval-event"}"""),
                Event("18", "t", "agent.message", """{"content":[{"type":"text","text":"resumed"}]}"""), End()),
            Session => SessionJson(),
            Events when sent++ > 0 => ReplyToTool(r, custom: true),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var initial = await host.PostAsync(Responses, Request(Responses, Agent, false).ToJsonString(), Key);
        var initialResult = JsonNode.Parse(await GatewayTests.Success(initial))!;
        var reference = initialResult["metadata"]!["moonshot"]!["session_reference"]!.GetValue<string>();
        var toolId = Assert.Single(initialResult["output"]!.AsArray(), n => (string?)n?["type"] == "function_call")!["call_id"]!.GetValue<string>();
        var body = Request(Responses, Agent, false);
        body["input"] = new JsonArray(new JsonObject { ["type"] = "function_call_output", ["call_id"] = toolId, ["output"] = "found" });
        Options(body, Responses)["session_reference"] = reference;
        using var second = await host.PostAsync(Responses, body.ToJsonString(), Key);
        Assert.Contains("resumed", await GatewayTests.Success(second));
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task Stream_error_is_not_a_successful_turn_or_a_retry()
    {
        var fixture = SuccessTurn(true, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Tail + "&include_deltas=true" => Sse(Control(), Echo(), "event: error\ndata: {\"error\":{\"type\":\"server_error\",\"message\":\"provider stream failed\"}}\n\n"),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(reply));
        Assert.Contains(frames, n => (string?)n["type"] == "error" && (string?)n["errorText"] == "provider stream failed");
        Assert.Contains(frames, n => (string?)n["type"] == "finish" && (string?)n["finishReason"] == "error");
        Assert.Single(host.Requests, r => r.Path.StartsWith(Events + "/stream"));
    }

    [Theory]
    [InlineData(Web)]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Steering_uses_the_existing_route_and_leaves_an_idle_session_untouched(string route)
    {
        var fixture = SuccessTurn(true, false);
        var running = false;
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Session when running => FixtureHost.Json("""{"id":"opaque-session","agent_id":"project/desk","environment_id":"cloud","status":"running"}"""),
            Session => SessionJson(),
            Events when (string?)r.Body?["type"] == "steer" => Versioned(r, FixtureHost.Json("""{"event_id":"steered"}""", HttpStatusCode.Accepted)),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var first = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var session = GatewayTests.Part(await GatewayTests.Success(first), "tool-output-available")["output"]!["session_reference"]!.GetValue<string>();
        var payload = Request(route, Agent, false);
        payload[route == Responses ? "input" : "messages"] = new JsonArray();
        var options = Options(payload, route);
        options["session_reference"] = session;
        options["session_input"] = new JsonObject { ["submission_id"] = Guid.NewGuid().ToString(), ["text"] = "Keep it short" };
        using var idle = await host.PostAsync(route, payload.ToJsonString(), Key);
        Assert.False((bool?)JsonNode.Parse(await GatewayTests.Success(idle))!["accepted"]);
        Assert.Single(host.Requests, r => r.Path == Events);
        running = true;
        for (var i = 0; i < 2; i++)
        {
            using var accepted = await host.PostAsync(route, payload.ToJsonString(), Key);
            Assert.True((bool?)JsonNode.Parse(await GatewayTests.Success(accepted))!["accepted"]);
        }
        var steer = host.Requests.Where(r => (string?)r.Body?["type"] == "steer").ToArray();
        Assert.Equal(2, steer.Length);
        Assert.Equal(steer[0].Headers["Idempotency-Key"], steer[1].Headers["Idempotency-Key"]);
        Assert.Equal(steer[0].RawBody, steer[1].RawBody);
        Assert.Equal("Keep it short", (string?)steer[0].Body!["events"]![0]!["data"]!["content"]![0]!["text"]);
        Assert.Single(host.Requests, r => r.Stream);
        using var wrongKey = await host.PostAsync(route, payload.ToJsonString(), (Key.Item1, "wrong-key"));
        Assert.Equal(HttpStatusCode.NotFound, wrongKey.StatusCode);
        Assert.Equal(3, host.Requests.Count(r => r.Path == Events));
    }

    [Fact]
    public async Task Steered_echo_and_throttled_reconnect_preserve_the_active_turn_without_resubmitting()
    {
        var fixture = SuccessTurn(true, false);
        var reopened = 0;
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            Tail + "&include_deltas=true" => Sse(Control(), Echo(), Event("5", "steered", "user.message", """{"content":[]}"""),
                Event("6", "part", "agent.delta", """{"kind":"text","delta":"ans"}""")),
            Events + "/stream?cursor=6&include_deltas=true" when reopened++ == 0 => RateLimit(),
            Events + "/stream?cursor=6&include_deltas=true" => Sse(Event("7", "final", "agent.message", """{"content":[{"type":"text","text":"answer"}]}"""), End()),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(reply));
        Assert.Equal("answer", string.Concat(frames.Where(n => (string?)n["type"] == "text-delta").Select(n => (string?)n["delta"])));
        Assert.False(reply.Headers.Contains(GatewayRetryHeaders.ShouldRetry));
        Assert.Single(host.Requests, r => r.Path == Events);
        Assert.Equal(2, reopened);
    }

    [Theory]
    [InlineData(Web)]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Retry_checkpoint_reuses_the_session_and_original_idempotency_key(string route)
    {
        var fixture = SuccessTurn(true, true);
        var sends = 0;
        await using var host = await FixtureHost.StartAsync(r => r.Path == Events && sends++ == 0 ? RateLimit(seconds: 3, milliseconds: "2500") : fixture(r),
            moonshotJinaBlackForestLabs: true);
        var payload = Request(route, Agent, true).ToJsonString();
        using var reply = await host.PostAsync(route, payload, Key, (GatewayRetryHeaders.Checkpoint, "1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal("application/json", reply.Content.Headers.ContentType?.MediaType);
        Assert.Equal("true", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Equal("2500", Header(reply, GatewayRetryHeaders.AfterMilliseconds));
        Assert.Equal("3", Header(reply, GatewayRetryHeaders.After));
        var retry = Header(reply, GatewayRetryHeaders.Checkpoint);
        Assert.NotNull(retry);
        Assert.DoesNotContain("opaque-session", retry);
        Assert.Equal(1, sends);

        using var mismatch = await host.PostAsync(route, payload.Replace("hello", "another request"), Key, (GatewayRetryHeaders.Checkpoint, retry));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        using var wrongKey = await host.PostAsync(route, payload, (Key.Item1, "wrong-key"), (GatewayRetryHeaders.Checkpoint, retry));
        Assert.Equal(HttpStatusCode.NotFound, wrongKey.StatusCode);

        using var success = await host.PostAsync(route, payload, Key, (GatewayRetryHeaders.Checkpoint, retry));
        Assert.Contains("answer", await GatewayTests.Success(success));
        Assert.Single(host.Requests, r => r.Path == Sessions);
        var posts = host.Requests.Where(r => r.Path == Events).ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].RawBody, posts[1].RawBody);
        Assert.Equal(posts[0].Headers["Idempotency-Key"], posts[1].Headers["Idempotency-Key"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quota_and_fresh_write_without_checkpoint_do_not_opt_in_to_replay(bool quota)
    {
        var fixture = SuccessTurn(true, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path == Events ? RateLimit(quota, seconds: 60) : fixture(r),
            moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal("false", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Null(Header(reply, GatewayRetryHeaders.After));
        Assert.Null(Header(reply, GatewayRetryHeaders.Checkpoint));
        Assert.Contains(quota ? "quota_exceeded" : "retry_requires_checkpoint", await reply.Content.ReadAsStringAsync());
        Assert.Single(host.Requests, r => r.Path == Events);
    }

    [Theory]
    [InlineData(429, 0)]
    [InlineData(429, 66)]
    [InlineData(503, 5)]
    public async Task Preflight_limits_and_overload_return_immediately_without_gateway_backoff(int status, int seconds)
    {
        await using var host = await FixtureHost.StartAsync(r =>
        {
            Assert.Equal(Environments, r.Path);
            if (status == 429) return RateLimit(seconds: seconds);
            var response = FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }, moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Responses, Request(Responses, Agent, false).ToJsonString(), Key);
        Assert.Equal(status, (int)reply.StatusCode);
        Assert.Equal("true", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Equal(seconds.ToString(), Header(reply, GatewayRetryHeaders.After));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Preflight_limit_uses_an_absolute_reset_and_echoes_checkpoint_opt_in()
    {
        await using var host = await FixtureHost.StartAsync(_ =>
        {
            var response = FixtureHost.Json("""{"error":{"code":"rate_limit_exceeded"}}""", HttpStatusCode.TooManyRequests);
            response.Headers.Add("retry-after-ms", "invalid");
            response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddSeconds(20).ToUnixTimeSeconds().ToString());
            return response;
        }, moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key, (GatewayRetryHeaders.Checkpoint, "1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal("true", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Equal("1", Header(reply, GatewayRetryHeaders.Checkpoint));
        Assert.InRange(long.Parse(Header(reply, GatewayRetryHeaders.AfterMilliseconds)!), 15_000, 20_000);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Temporary_limit_without_a_delay_leaves_backoff_to_the_client()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"error":{"type":"rate_limit_reached_error"}}""",
            HttpStatusCode.TooManyRequests), moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal("true", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Null(Header(reply, GatewayRetryHeaders.After));
        Assert.Null(Header(reply, GatewayRetryHeaders.AfterMilliseconds));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Overload_during_write_does_not_claim_that_the_turn_can_be_replayed()
    {
        var fixture = SuccessTurn(true, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path == Events ? FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable) : fixture(r),
            moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key, (GatewayRetryHeaders.Checkpoint, "1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
        Assert.Equal("false", Header(reply, GatewayRetryHeaders.ShouldRetry));
        Assert.Null(Header(reply, GatewayRetryHeaders.Checkpoint));
        Assert.Contains("write_outcome_unknown", await reply.Content.ReadAsStringAsync());
        Assert.Single(host.Requests, r => r.Path == Events);
    }

    [Fact]
    public async Task Execution_rate_limits_keep_partial_output_without_replaying_or_continuing_the_turn()
    {
        var fixture = SuccessTurn(true, false);
        await using var host = await FixtureHost.StartAsync(r => r.Path == Tail + "&include_deltas=true" ? Sse(Control(), Echo(),
            Event("5", "partial", "agent.message", """{"content":[{"type":"text","text":"partial result"}]}"""),
            Event("6", "limit", "session.error", """{"error_type":"rate_limited","message":"model limit"}"""),
            Event("7", "stop", "session.status", """{"status":"idle","stop_reason":{"type":"error"}}""")) : fixture(r),
            moonshotJinaBlackForestLabs: true);
        using var reply = await host.PostAsync(Web, Request(Web, Agent, true).ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(reply));
        Assert.Contains(frames, n => (string?)n["delta"] == "partial result");
        var finish = Assert.Single(frames, n => (string?)n["type"] == "finish");
        Assert.Equal("error", (string?)finish["finishReason"]);
        Assert.Equal("rate_limited", (string?)finish["messageMetadata"]?["providerMetadata"]?["moonshot"]?["execution_error_type"]);
        Assert.False(reply.Headers.Contains(GatewayRetryHeaders.ShouldRetry));
        Assert.Single(host.Requests, r => r.Path == Events);
        Assert.Single(host.Requests, r => r.Stream);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/continue", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Web, true)]
    [InlineData(Chat, true)]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Messages, false)]
    public async Task Exact_version_artifacts_and_session_files_are_provider_executed_mcp_output(string route, bool stream)
    {
        var fixture = SuccessTurn(stream, false);
        const string artifact = "/v1/artifacts/opaque%2Fid/content?version=2";
        const string file = Session + "/filesystem/raw?path=reports%2Fcopy.bin";
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            var p when p == Tail + (stream ? "&include_deltas=true" : "") => Sse(Control(), Echo(),
                Event("5", "use", "agent.tool_use", """{"tool_use":{"id":"save","name":"save_artifact","input":{}}}"""),
                Event("6", "result", "agent.tool_result", """
                    {"tool_result":{"tool_use_id":"save","is_error":false,"structured_content":[
                    {"type":"artifact","id":"opaque/id","version":"2","name":"report.xlsx","path":"/mnt/reports/report.xlsx"},
                    {"type":"artifact","id":"missing","version":"1","name":"missing.txt"},
                    {"type":"artifact","id":"other-session","version":"1","name":"private.txt"},
                    {"type":"artifact","id":"opaque/id","version":"2","name":"report.xlsx"},
                    {"type":"file","path":"reports/copy.bin","title":"copy.bin","file_id":"native"},
                    {"type":"file","path":"../unexpected","title":"unsafe"}],"content":[]}}
                    """), Event("7", "final", "agent.message", """{"content":[{"type":"text","text":"result ready"}]}"""), End()),
            "/v1/artifacts/opaque%2Fid?version=2" => Versioned(r, FixtureHost.Json("""{"id":"opaque/id","version":"2","session_id":"opaque-session","size_bytes":4}""")),
            artifact => Versioned(r, new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) }),
            "/v1/artifacts/missing?version=1" => FixtureHost.Json("{}", HttpStatusCode.NotFound),
            "/v1/artifacts/other-session?version=1" => FixtureHost.Json("""{"id":"other-session","version":"1","session_id":"another-session"}"""),
            Session + "/filesystem?prefix=reports" => FixtureHost.Json("""{"items":[{"path":"reports/copy.bin","is_dir":false}]}"""),
            file => Versioned(r, new(HttpStatusCode.OK) { Content = new ByteArrayContent([254, 128, 0]) }),
            _ => fixture(r)
        }, moonshotJinaBlackForestLabs: true);
        using var response = await host.PostAsync(route, Request(route, Agent, stream).ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("download_file", wire);
        Assert.Contains("\"type\":\"resource\"", wire);
        Assert.Contains("AQIDBA==", wire);
        Assert.Contains("/oAA", wire);
        Assert.Contains("Could not download this Kimi output.", wire);
        Assert.Contains("The Kimi artifact did not match this session and version.", wire);
        Assert.Contains("result ready", wire);
        Assert.Single(host.Requests, r => r.Path == artifact);
        Assert.Single(host.Requests, r => r.Path == file);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? Assert.Single(values) : null;

    private static HttpResponseMessage RateLimit(bool quota = false, int seconds = 0, string? milliseconds = null)
    {
        var error = quota ? "exceeded_current_quota_error" : "rate_limit_reached_error";
        var response = FixtureHost.Json($$$"""{"error":{"type":"{{{error}}}","message":"limited"}}""", HttpStatusCode.TooManyRequests);
        if (!quota) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        if (milliseconds is not null) response.Headers.Add("retry-after-ms", milliseconds);
        return response;
    }

    private static Func<FixtureHost.UpstreamRequest, HttpResponseMessage> SuccessTurn(bool stream, bool reuse) => r => Versioned(r, r.Path switch
    {
        Environments => FixtureHost.Json("""{"items":[{"id":"wait","scope":"official","config":{"type":"cloud"},"build_status":"building"}],"next_page_token":"next"}"""),
        Environments + "&page_token=next" => FixtureHost.Json("""{"items":[{"id":"cloud","scope":"official","config":{"type":"cloud"},"build_status":"ready"}]}"""),
        Sessions => Create(r),
        Session when reuse => SessionJson(),
        Events => Input(r),
        _ when r.Path == Tail + (stream ? "&include_deltas=true" : "") => Sse(Control(),
            Event("1", "stale-user", "user.message", """{"content":[]}"""),
            Event("2", "stale-output", "agent.message", """{"content":[{"type":"text","text":"stale output"}]}"""),
            Event("3", "stale-idle", "session.status", """{"status":"idle","stop_reason":{"type":"end_turn"}}"""),
            Echo(), Event("5", "child-output", "agent.message", """{"content":[{"type":"text","text":"child draft"}]}""", "child"),
            stream ? Event("6", "delta-res", "agent.delta", """{"kind":"text","delta":"answer"}""") : ": hb\n\n",
            Event("7", "final-res", "agent.message", """{"content":[{"type":"text","text":"answer"}]}"""),
            Event("8", "usage-res", "session.usage", """{"usage":{"input_tokens":8,"cached_input_tokens":2,"output_tokens":6,"reasoning_output_tokens":1,"total_tokens":14}}"""), End()),
        _ => throw new InvalidOperationException(r.Path)
    });

    private static HttpResponseMessage Versioned(FixtureHost.UpstreamRequest r, HttpResponseMessage response)
    {
        Assert.Equal("api.moonshot.ai", r.Host);
        Assert.Equal("2026-09-01-beta", r.Headers["kimi-api-version"]);
        Assert.Equal("Bearer moonshot-fixture", r.Headers["Authorization"]);
        return response;
    }

    private static HttpResponseMessage Create(FixtureHost.UpstreamRequest r)
    {
        Assert.Equal("POST", r.Method);
        Assert.True(r.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal("project/desk", (string?)r.Body?["agent_id"]);
        Assert.Equal("cloud", (string?)r.Body?["environment_id"]);
        return SessionJson(HttpStatusCode.Created);
    }

    private static HttpResponseMessage SessionJson(HttpStatusCode status = HttpStatusCode.OK) => FixtureHost.Json("""
        {"id":"opaque-session","agent_id":"project/desk","environment_id":"cloud","status":"idle",
        "usage":{"input_tokens":5,"cached_input_tokens":1,"output_tokens":2,"reasoning_output_tokens":0,"total_tokens":7}}
        """, status);

    private static HttpResponseMessage Input(FixtureHost.UpstreamRequest r)
    {
        Assert.Equal("POST", r.Method);
        Assert.True(r.Headers.ContainsKey("Idempotency-Key"));
        var input = Assert.Single(r.Body!["events"]!.AsArray());
        Assert.Equal("user.message", (string?)input!["type"]);
        Assert.Equal("hello", (string?)input["data"]!["content"]![0]!["text"]);
        return FixtureHost.Json("""{"event_id":"queued-id"}""", HttpStatusCode.Accepted);
    }

    private static HttpResponseMessage ReplyToTool(FixtureHost.UpstreamRequest r, bool custom)
    {
        var input = Assert.Single(r.Body!["events"]!.AsArray());
        Assert.Equal(custom ? "user.custom_tool_result" : "user.tool_confirmation", (string?)input!["type"]);
        Assert.Equal("approval-event", (string?)input["data"]!["event_id"]);
        Assert.Null(input["data"]!["session_thread_id"]);
        Assert.Equal(custom ? "found" : "deny", custom ? (string?)input["data"]!["content"]![0]!["text"] : (string?)input["data"]!["result"]);
        return FixtureHost.Json("{}", HttpStatusCode.Accepted);
    }

    private static JsonObject Request(string route, string model, bool stream)
    {
        var request = GatewayTests.Request(route, model, stream);
        if (route == Web) request["messages"] = JsonNode.Parse("""[{"id":"current","role":"user","parts":[{"type":"text","text":"hello"}]}]""");
        else if (route == Responses) request["input"] = "hello";
        else request["messages"] = JsonNode.Parse("""[{"role":"user","content":"hello"}]""");
        return request.AsObject();
    }

    private static JsonObject Options(JsonObject request, string route)
    {
        JsonObject root = request;
        if (route == Web) root = (JsonObject)(request["providerMetadata"] ??= new JsonObject());
        var provider = (JsonObject)(root["moonshot"] ??= new JsonObject());
        return (JsonObject)(provider["hosted_agents"] ??= new JsonObject());
    }

    private static string Control() => "event: control\nid: 0\ndata: {\"cursor\":\"0\",\"reason\":\"tail\"}\n\n";
    private static string Echo() => Event("4", "queued-id", "user.message", """{"content":[{"type":"text","text":"hello"}]}""");
    private static string End() => Event("99", "turn-stop", "session.status", """{"status":"idle","stop_reason":{"type":"end_turn"}}""");
    private static string Event(string cursor, string id, string type, string data, string? thread = null) => $"event: {type}\nid: {cursor}\ndata: "
        + new JsonObject { ["id"] = id, ["type"] = type, ["data"] = JsonNode.Parse(data), ["session_thread_id"] = thread, ["processed_at"] = "2026-12-01T00:00:00Z" }.ToJsonString() + "\n\n";
    private static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK) { Content = new StringContent(string.Concat(frames), Encoding.UTF8, "text/event-stream") };
    private static JsonNode[] Frames(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
}
