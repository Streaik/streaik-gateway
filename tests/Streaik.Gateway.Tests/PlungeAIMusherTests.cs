using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class PlungeAIMusherTests
{
    private static readonly (string, string) Plunge = ("X-PlungeAI-Key", "ozk_test-fixture");
    private static readonly (string, string) Musher = ("X-Musher-Key", "mush_inf_test.fixture");
    private static readonly (string, string) Slug = ("X-Musher-Slug", "test-west");
    private static readonly (string, string) Hash = ("X-Musher-Hash", "abc");
    private const string Agent = "plungeai/agent/saved-bot", Run = "/v1/executions/exec-test";
    private const string Saved = """{"workflow":{"id":"saved-bot","kind":"bot"}}""";
    private const string Paused = """{"execution_id":"exec-test","status":"needs_approval","continuation":{"status":"needs_approval","pending_action":{"tool":"send_email","summary":"Send the draft"}}}""";
    private const string Completed = """{"execution_id":"exec-test","status":"completed"}""";
    private const string CompletedMessage = """{"id":"msg_1","type":"message","model":"alias","role":"assistant","content":[{"type":"text","text":"hi"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""";

    [Fact]
    public async Task Discovery_keeps_native_ids_and_uses_only_the_matching_protocol_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"openai/gpt-4o-mini","name":"GPT","max_output":2000},{"id":"cohere/retriever","capabilities":{"embedding":true}}]}"""),
            "/v1/workflows?kind=agent&limit=100&offset=0" => FixtureHost.Json("""{"workflows":[{"id":"shared","kind":"agent","shared":true},{"id":"my-agent","kind":"agent"}],"has_more":true}"""),
            "/v1/workflows?kind=agent&limit=100&offset=2" => FixtureHost.Json("""{"workflows":[{"id":"next-agent","kind":"agent"}],"has_more":false}"""),
            "/v1/workflows?kind=bot&limit=100&offset=0" => FixtureHost.Json("""{"workflows":[{"id":"saved-bot","kind":"bot","name":"Saved bot"}],"has_more":false}"""),
            "/openai/v1/models" => FixtureHost.Json("""{"data":[{"id":"my-alias","name":"Chat","top_provider":{"max_completion_tokens":4096}}]}"""),
            "/anthropic/v1/models" => FixtureHost.Json("""{"data":[{"id":"my-alias"},{"id":"claude-haiku-4-5","max_input_tokens":200000,"max_tokens":8000}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Plunge, Musher, Slug, Hash);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "plungeai/cohere/retriever" && (string?)m?["type"] == "embedding");
        Assert.Contains(models, m => (string?)m?["id"] == "plungeai/agent/next-agent");
        Assert.Contains(models, m => (string?)m?["id"] == Agent && m?["tags"]?.ToJsonString() == "[\"agent\"]");
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "plungeai/agent/shared");
        Assert.Single(models, m => (string?)m?["id"] == "musher/my-alias");
        Assert.Contains(models, m => (string?)m?["id"] == "musher/claude-haiku-4-5");
        Assert.All(host.Requests.Where(r => r.Host == "api.plungeai.com"), r => Assert.Equal("Bearer " + Plunge.Item2, r.Headers["Authorization"]));
        var anthropic = Assert.Single(host.Requests, r => r.Path == "/anthropic/v1/models");
        Assert.Equal("test-west-abc.llm.musher.ai", anthropic.Host);
        Assert.Equal(Musher.Item2, anthropic.Headers["x-api-key"]);
        Assert.False(anthropic.Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Musher.Item2, Assert.Single(host.Requests, r => r.Path == "/openai/v1/models").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("test.evil.example", "abc", "mush_inf_test.fixture")]
    [InlineData("test", "abc:8443", "mush_inf_test.fixture")]
    [InlineData("test", "abc/path?redirect=x", "mush_inf_test.fixture")]
    [InlineData("test", "", "mush_inf_test.fixture")]
    [InlineData("test", "abc", "mush_org-key")]
    public async Task Musher_refuses_invalid_hostname_parts_and_organization_keys(string slug, string hash, string key)
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var reply = await host.PostAsync("/v1/chat/completions", """{"model":"musher/alias","messages":[{"role":"user","content":"hi"}]}""",
            (Musher.Item1, key), (Slug.Item1, slug), (Hash.Item1, hash));
        Assert.Equal(key.StartsWith("mush_inf_") ? HttpStatusCode.BadRequest : HttpStatusCode.Unauthorized, reply.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Musher_anthropic_only_gateway_lists_and_runs_native_messages_in_api_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/openai/v1/models" or "/openai/v1/models/claude-alias" => FixtureHost.Json("""{"error":{"code":"endpoint_not_supported","message":"Disabled"}}""", HttpStatusCode.NotFound),
            "/anthropic/v1/models" => FixtureHost.Json("""{"data":[{"id":"claude-alias"}]}"""),
            "/anthropic/v1/models/claude-alias" => FixtureHost.Json("""{"id":"claude-alias","type":"model"}"""),
            "/anthropic/v1/messages" => Named(("message_start", $$"""{"type":"message_start","message":{{CompletedMessage}}}"""),
                ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
                ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello Musher"}}"""),
                ("content_block_stop", """{"type":"content_block_stop","index":0}"""), ("message_stop", """{"type":"message_stop"}""")),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var models = await host.GetAsync("/v1/models", Musher, Slug, Hash);
        Assert.Contains("musher/claude-alias", await GatewayTests.Success(models));
        using var chat = await host.PostAsync("/api/chat", """
            {"id":"musher-chat","model":"musher/claude-alias","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"hi"}]}]}
            """, Musher, Slug, Hash);
        Assert.Contains("Hello Musher", await GatewayTests.Success(chat));
        Assert.DoesNotContain(host.Requests, r => r.Path == "/openai/v1/chat/completions");
    }

    [Theory]
    [InlineData("plungeai", "/v1/chat/completions", "/v1/messages", "/v1/embeddings")]
    [InlineData("musher", "/openai/v1/chat/completions", "/anthropic/v1/messages", "/openai/v1/embeddings")]
    public async Task Inference_uses_native_messages_chat_and_embeddings(string provider, string chat, string messages, string embeddings)
    {
        await using var host = await Start(request => request.Path switch
        {
            var p when p == chat => FixtureHost.Sse(
                """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"alias","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":null}]}""",
                """{"error":{"message":"Unavailable","type":"api_error","code":"provider_unavailable"}}""", "[DONE]"),
            var p when p == messages && request.Stream => Named(("message_start", $$"""{"type":"message_start","message":{{CompletedMessage}}}"""),
                ("error", """{"type":"error","error":{"type":"api_error","message":"messages unavailable"}}""")),
            var p when p == messages => FixtureHost.Json(CompletedMessage),
            var p when p == embeddings => FixtureHost.Json("""{"object":"list","model":"alias","data":[{"object":"embedding","index":0,"embedding":[0.125]}],"usage":{"prompt_tokens":1,"total_tokens":1}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var headers = provider == "musher" ? new[] { Musher, Slug, Hash } : [Plunge];
        const string message = """
            "max_tokens":64,"messages":[{"role":"user","content":[{"type":"text","text":"hello","cache_control":{"type":"ephemeral"}}]}]
            """;
        using var chatResult = await host.PostAsync("/v1/chat/completions",
            $$"""{"model":"{{provider}}/alias","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"hi"}]}""", headers);
        Assert.Contains("hello", await GatewayTests.Success(chatResult));
        var chatRequest = Assert.Single(host.Requests, r => r.Path == chat);
        Assert.True((bool?)chatRequest.Body?["stream_options"]?["include_usage"]);
        Assert.Null(chatRequest.Body?["store"]);
        Assert.Equal("Bearer " + headers[0].Item2, chatRequest.Headers["Authorization"]);
        Assert.False(chatRequest.Headers.ContainsKey(Slug.Item1));
        Assert.False(chatRequest.Headers.ContainsKey(Hash.Item1));
        using var native = await host.PostAsync("/v1/messages", $$"""{"model":"{{provider}}/alias",{{message}}}""", headers);
        Assert.Equal("hi", (string?)(await Body(native))["content"]?[0]?["text"]);
        using var nativeStream = await host.PostAsync("/v1/messages", $$"""{"model":"{{provider}}/alias","stream":true,{{message}}}""", headers);
        Assert.Contains("messages unavailable", await GatewayTests.Success(nativeStream));
        Assert.All(host.Requests.Where(r => r.Path == messages), r =>
        {
            Assert.Equal(headers[0].Item2, r.Headers["x-api-key"]);
            Assert.False(r.Headers.ContainsKey("Authorization"));
            Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
            Assert.Equal("ephemeral", (string?)r.Body?["messages"]?[0]?["content"]?[0]?["cache_control"]?["type"]);
        });
        using var embedded = await host.PostAsync("/v1/embeddings", $$"""{"model":"{{provider}}/alias","input":["text"],"dimensions":1}""", headers);
        Assert.Equal(0.125, (double?)((await Body(embedded))["data"]?[0]?["embedding"]?[0]));
        Assert.Equal("alias", (string?)Assert.Single(host.Requests, r => r.Path == embeddings).Body?["model"]);
    }

    [Fact]
    public async Task Plunge_agent_checks_approval_then_follows_up_on_the_same_execution()
    {
        var decided = false;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/workflows/saved-bot" => FixtureHost.Json(Saved),
            "/v1/execute" => Execution(FixtureHost.Json("""{"success":true,"workflow_id":"different-workflow-id","content":"Waiting for review"}""")),
            Run => FixtureHost.Json(decided ? Completed : Paused),
            Run + "/conversation" => FixtureHost.Json("""{"messages":[]}"""),
            Run + "/continue" => Approve(request),
            Run + "/followup" => FixtureHost.Json("""{"execution_id":"exec-test","status":"completed","content":"Second reply"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", $$"""{"model":"{{Agent}}","input":"Prepare a draft"}""", Plunge);
        var pending = await Body(first);
        Assert.Equal("incomplete", (string?)pending["status"]);
        var review = Item(pending, "mcp_approval_request");
        var decision = new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = review["id"]!.DeepClone(), ["approve"] = true };
        var resume = new JsonObject { ["model"] = Agent, ["input"] = new JsonArray(Item(pending, "mcp_call").DeepClone(), review.DeepClone(), decision),
            ["streaik_mcp_approvals"] = pending["metadata"]!["streaik_mcp_approvals"]!.DeepClone() };
        using var noProof = await host.PostAsync("/v1/responses", new JsonObject { ["model"] = Agent, ["input"] = resume["input"]!.DeepClone() }.ToJsonString(), Plunge);
        Assert.Equal(HttpStatusCode.Forbidden, noProof.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/continue"));
        using var resumed = await host.PostAsync("/v1/responses", resume.ToJsonString(), Plunge);
        var done = await Body(resumed);
        Assert.Equal("completed", (string?)done["status"]);
        var follow = new JsonObject { ["model"] = Agent, ["input"] = new JsonArray(Item(done, "mcp_call").DeepClone(), JsonNode.Parse("""{"role":"user","content":"More detail"}""")) };
        using var followed = await host.PostAsync("/v1/responses", follow.ToJsonString(), Plunge);
        Assert.Contains("Second reply", await GatewayTests.Success(followed));
        Assert.Equal("saved-bot", (string?)Assert.Single(host.Requests, r => r.Path == "/v1/execute").Body?["agent"]);
        Assert.Equal("More detail", (string?)Assert.Single(host.Requests, r => r.Path == Run + "/followup").Body?["text"]);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/cancel"));
        using var replayed = await host.PostAsync("/v1/responses", resume.ToJsonString(), Plunge);
        Assert.False(replayed.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Path == Run + "/continue");

        HttpResponseMessage Approve(FixtureHost.UpstreamRequest request)
        {
            Assert.True((bool?)request.Body?["approve"]);
            Assert.Equal("once", (string?)request.Body?["allow_scope"]);
            decided = true;
            return FixtureHost.Json("""{"execution_id":"exec-test","status":"completed","content":"Approved output"}""");
        }
    }

    [Fact]
    public async Task Plunge_agent_api_chat_formats_genuine_provider_approvals_and_keeps_the_receipt()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/workflows/saved-bot" => FixtureHost.Json(Saved),
            "/v1/execute" => Execution(Named(("workflow_result", """{"data":{"final_task_id":"final"}}"""))),
            Run => FixtureHost.Json(Paused),
            Run + "/output" => FixtureHost.Json("""{"status":"needs_approval","content":"Waiting for review"}"""),
            Run + "/conversation" => FixtureHost.Json("""{"messages":[]}"""),
            Run + "/continue" when (string?)request.Body?["answer"] == "No. Do not perform the requested action." && request.Body?["approve"] is null
                => FixtureHost.Json("""{"status":"completed","content":"Not sent"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var chat = JsonNode.Parse($$"""
            {"id":"plunge-chat","model":"{{Agent}}","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"Check this"}]}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Plunge);
        var frames = (await GatewayTests.Success(first)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var approval = Assert.Single(frames, item => (string?)item["type"] == "tool-approval-request");
        var proposal = Assert.Single(frames, item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], approval["toolCallId"]));
        var receipt = Assert.Single(frames, item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("plungeai-session-") == true);
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "plungeai_session", ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = proposal["toolName"]!.DeepClone(), ["state"] = "approval-responded",
                ["providerExecuted"] = true, ["toolCallId"] = proposal["toolCallId"]!.DeepClone(), ["input"] = proposal["input"]!.DeepClone(),
                ["toolMetadata"] = proposal["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = false } }) });
        using var resumed = await host.PostAsync("/api/chat", chat.ToJsonString(), Plunge);
        Assert.Contains("Not sent", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, r => r.Path == "/v1/execute");
    }

    [Fact]
    public async Task Plunge_agent_resumes_a_native_question_as_an_answer_not_an_approval()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/workflows/saved-bot" => FixtureHost.Json(Saved),
            "/v1/execute" => Execution(FixtureHost.Json("""{"success":true,"content":"Waiting for input"}""")),
            Run => FixtureHost.Json("""{"status":"needs_input","continuation":{"status":"question","question":"Which office?"}}"""),
            Run + "/conversation" => FixtureHost.Json("""{"messages":[]}"""),
            Run + "/continue" when (string?)request.Body?["answer"] == "The London office" && request.Body?["approve"] is null
                => FixtureHost.Json("""{"status":"completed","content":"London selected"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", $$"""{"model":"{{Agent}}","input":"Pick an office"}""", Plunge);
        var result = await Body(first);
        var question = Item(result, "function_call");
        Assert.Equal("ai_input_required", (string?)question["name"]);
        Assert.Contains("Which office?", (string?)question["arguments"]);
        var answer = new JsonObject { ["type"] = "function_call_output", ["call_id"] = question["call_id"]!.DeepClone(),
            ["output"] = """{"action":"accept","content":{"answer":"The London office"}}""" };
        using var second = await host.PostAsync("/v1/responses", new JsonObject { ["model"] = Agent,
            ["input"] = new JsonArray(Item(result, "mcp_call").DeepClone(), question.DeepClone(), answer) }.ToJsonString(), Plunge);
        Assert.Contains("London selected", await GatewayTests.Success(second));
    }

    [Fact]
    public async Task Plunge_agent_streams_named_events_and_emits_the_terminal_stored_result()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/workflows/saved-bot" => FixtureHost.Json(Saved),
            "/v1/execute" when request.Stream && (bool?)request.Body?["stream"] == true => Execution(Named(
                ("workflow_started", """{"execution_id":"exec-test","data":{}}"""),
                ("token", """{"task_id":"final","delta":"Hello "}"""),
                ("token", """{"task_id":"final","delta":"world"}"""),
                ("workflow_completed", """{"data":{"final_task_id":"final"}}"""),
                ("workflow_result", """{"data":{"final_task_id":"final"}}"""))),
            Run => FixtureHost.Json(Completed),
            Run + "/output" => FixtureHost.Json("""{"execution_id":"exec-test","status":"completed","content":"Hello world!"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", $$"""{"model":"{{Agent}}","stream":true,"input":"Say hello"}""", Plunge);
        var raw = await GatewayTests.Success(response);
        Assert.Contains("response.output_text.delta", raw);
        Assert.Contains("\"delta\":\"Hello \"", raw);
        Assert.Contains("Hello world!", raw);
        Assert.Contains("response.completed", raw);
        Assert.Contains("plungeai_session", raw);
    }

    [Fact]
    public async Task Plunge_agent_disconnect_cancels_the_upstream_execution()
    {
        var pipe = new Pipe();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("event: heartbeat\ndata: {\"execution_id\":\"exec-test\"}\n\n"));
        await using var host = await Start(request => request.Path switch
        {
            "/v1/workflows/saved-bot" => FixtureHost.Json(Saved),
            "/v1/execute" => Execution(new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream())
                { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } }),
            Run + "/cancel" => Cancel(),
            _ => throw new InvalidOperationException(request.Path)
        });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
            { Content = new StringContent($$"""{"model":"{{Agent}}","stream":true,"input":"Wait"}""", Encoding.UTF8, "application/json") };
            request.Headers.Add(Plunge.Item1, Plunge.Item2);
            using (var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[128];
                Assert.True(await stream.ReadAsync(buffer, timeout.Token) > 0);
            }
            await cancelled.Task.WaitAsync(timeout.Token);
        }
        finally { await pipe.Writer.CompleteAsync(); }

        HttpResponseMessage Cancel()
        {
            cancelled.TrySetResult();
            return FixtureHost.Json("""{"success":true,"cancelled":"exec-test"}""");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddPlungeAI().AddMusher().AddStreaikReferences(),
            additionalHttpClients: ["plungeai", "musher"], fixtureProviderSettings: false);

    private static HttpResponseMessage Named(params (string Name, string Data)[] frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(frames.Select(frame => $"event: {frame.Name}\ndata: {frame.Data}\n\n")), Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage Execution(HttpResponseMessage response)
    {
        response.Headers.Add("X-Execution-Id", "exec-test");
        response.Headers.Add("x-ocean-tasks", "1");
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static JsonNode Item(JsonNode response, string type) => response["output"]!.AsArray().Single(item => (string?)item?["type"] == type)!;
}
