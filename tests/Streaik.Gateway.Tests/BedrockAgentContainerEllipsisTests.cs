using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class BedrockAgentContainerEllipsisTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private static readonly (string, string) Bedrock = ("X-AmazonBedrock-Key", "fixture-bedrock");
    private static readonly (string, string) Agent = ("X-AgentContainer-Key", "fixture-agentcontainer");
    private static readonly (string, string) Ellipsis = ("X-Ellipsis-Key", "fixture-ellipsis");
    private const string Future = "{\"nested\":[false,null,0,9007199254740993]}";

    [Fact]
    public async Task Catalogs_are_gated_and_retain_native_model_ids()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("bedrock.eu-west-1.amazonaws.com", "/foundation-models") => FixtureHost.Json("""
                {"modelSummaries":[{"modelId":"openai.gpt-oss-120b-1:0","modelName":"GPT OSS","providerName":"OpenAI","outputModalities":["TEXT"]}]}
                """),
            ("agentcontainer.co", "/api/v1/agents?limit=100") => FixtureHost.Json("""
                {"data":[{"id":"agent-1","name":"First"}],"pageInfo":{"hasMore":true,"nextCursor":"second/+"}}
                """),
            ("agentcontainer.co", "/api/v1/agents?limit=100&cursor=second%2F%2B") => FixtureHost.Json("""
                {"data":[{"id":"agent-2","name":"Second"},{"id":"archived","archivedAt":"2026-01-01"}]}
                """),
            ("api.ellipsis.dev", "/v1/account/models") => FixtureHost.Json("""
                {"models":[{"id":"vendor/codex-next","harness":"codex","display_name":"Next"}]}
                """),
            ("api.ellipsis.dev", "/v1/agents") => FixtureHost.Json("""
                {"agents":[{"id":"saved","name":"Saved Agent"},{"id":"off","config":{"ellipsis":{"enabled":false}}}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("agentcontainer/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Bedrock, Agent, Ellipsis);
        var models = (await Json(configured))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        foreach (var id in new[] { "amazonbedrock/openai.gpt-oss-120b-1:0", "agentcontainer/agent-1/conversation", "agentcontainer/agent-2/task",
                     "ellipsis/claude_code", "ellipsis/codex", "ellipsis/codex/vendor/codex-next", "ellipsis/agent/saved" })
            Assert.Equal("language", (string?)models[id]!["type"]);
        Assert.DoesNotContain(models.Keys, id => id.Contains("archived", StringComparison.Ordinal) || id == "ellipsis/agent/off");
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + (request.Host switch
        { "agentcontainer.co" => Agent.Item2, "api.ellipsis.dev" => Ellipsis.Item2, _ => Bedrock.Item2 }), request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Bedrock_routes_through_native_chat_and_keeps_scoped_options(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("bedrock-runtime.eu-west-1.amazonaws.com", "/openai/v1/chat/completions"), (request.Host, request.Path));
            return request.Stream ? FixtureHost.Sse("""
                {"id":"turn","object":"chat.completion.chunk","created":1,"model":"openai.gpt-oss-120b-1:0","choices":[{"index":0,"delta":{"role":"assistant","content":"bedrock reply"},"finish_reason":null}],"bedrock_trace":{"native":[0,null]}}
                """, """
                {"id":"turn","object":"chat.completion.chunk","created":1,"model":"openai.gpt-oss-120b-1:0","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}
                """, "[DONE]") : FixtureHost.Json("""
                {"id":"turn","object":"chat.completion","created":1,"model":"openai.gpt-oss-120b-1:0","choices":[{"index":0,"message":{"role":"assistant","content":"bedrock reply"},"finish_reason":"stop"}],"bedrock_trace":{"native":[0,null]}}
                """);
        });
        var body = GatewayTests.Request(route, "amazonbedrock/openai.gpt-oss-120b-1:0", stream);
        var options = new JsonObject { ["future"] = JsonNode.Parse(Future), ["stream"] = !stream, ["model"] = "wrong", ["authorization"] = "wrong" };
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["amazonbedrock"] = options };
        else body["amazonbedrock"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Bedrock, GatewayTests.AnthropicVersion);
        var result = await GatewayTests.Success(response);
        Assert.Contains("bedrock reply", result);
        Assert.Contains("bedrock_trace", result);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("Bearer fixture-bedrock", sent.Headers["Authorization"]);
        Assert.Equal("openai.gpt-oss-120b-1:0", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["future"]));
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task AgentContainer_uploads_without_forwarding_credentials_and_replays_conversation_receipt()
    {
        var turn = 1;
        await using var host = await Start(request =>
        {
            if (request.Host == "files.agentcontainer.test")
            {
                Assert.Equal("PUT", request.Method);
                Assert.Equal("abc", request.RawBody);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK);
            }
            Assert.Equal("Bearer fixture-agentcontainer", request.Headers["Authorization"]);
            return request.Path switch
            {
                "/api/v1/uploads/prepare" => FixtureHost.Json("""
                    {"uploadId":"upload-1","uploadUrl":"https://files.agentcontainer.test/write?signature=secret","headers":{"authorization":"fixture-agentcontainer"}}
                    """),
                "/api/v1/uploads/complete" => FixtureHost.Json("""{"id":"uploaded"}"""),
                "/api/v1/agents/agent-1/conversations" => Create(request),
                "/api/v1/tasks/task-1" => FixtureHost.Json("""
                    {"id":"task-1","agentId":"agent-1","mode":"conversation","status":"awaiting_input","tokenUsage":{"inputTokens":3,"outputTokens":4},
                     "api_key":"fixture-agentcontainer","trace":{"nested":[false,null,0,9007199254740993]}}
                    """),
                "/api/v1/conversations/task-1/messages?limit=100&order=asc" => FixtureHost.Json("""
                    {"data":[{"role":"assistant","turnNumber":1,"content":"first reply"},{"role":"assistant","turnNumber":2,"content":"second reply"}]}
                    """),
                "/api/v1/conversations/task-1/messages" => Continue(request),
                var path when path.StartsWith("/api/v1/conversations/task-1/activities?", StringComparison.Ordinal) => Activity(path),
                "/api/v1/tasks/task-1/files?limit=100" => FixtureHost.Json("""{"data":[{"id":"file-1","filename":"report.txt","contentType":"text/plain"}]}"""),
                "/api/v1/tasks/task-1/files/file-1" => new(HttpStatusCode.OK) { Content = new StringContent("output") },
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var first = await host.PostAsync(Responses, """
            {"model":"agentcontainer/agent-1/conversation","input":[{"role":"user","content":[{"type":"input_text","text":"first"},
             {"type":"input_file","filename":"test.txt","file_data":"data:text/plain;base64,YWJj"}]}],"agentcontainer":{"idempotencyKey":"custom-1",
             "extra":{"nested":[false,null,0,9007199254740993]},"agentId":"override","api_key":"override","message":"wrong"}}
            """, Agent);
        var result = await Json(first);
        var record = Assert.Single(result["output"]!.AsArray(), item => (string?)item?["name"] == "create_agentcontainer_conversation");
        Assert.Contains("first reply", result.ToJsonString());
        Assert.DoesNotContain("second reply", result.ToJsonString());
        Assert.Contains("data:text/plain;base64,b3V0cHV0", result.ToJsonString());
        Assert.DoesNotContain(Agent.Item2, result.ToJsonString());
        Assert.Equal(7, (int?)result["usage"]?["total_tokens"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), result["providerMetadata"]?["agentcontainer"]?["task"]?["trace"]));

        var next = new JsonObject { ["model"] = "agentcontainer/agent-1/conversation", ["stream"] = true,
            ["input"] = new JsonArray(record!.DeepClone(), JsonNode.Parse("""{"role":"user","content":"continue"}""")) };
        using var second = await host.PostAsync(Responses, next.ToJsonString(), Agent);
        var events = await GatewayTests.Success(second);
        Assert.Contains("response.completed", events);
        Assert.Contains("second reply", events);
        Assert.DoesNotContain("first reply", events);
        Assert.Single(host.Requests, req => req.Path == "/api/v1/agents/agent-1/conversations");

        static HttpResponseMessage Create(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("custom-1", request.Headers["Idempotency-Key"]);
            Assert.Equal("first", (string?)request.Body!["message"]);
            Assert.Equal("uploaded", (string?)request.Body["inputFiles"]?[0]?["fileId"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), request.Body["extra"]));
            Assert.Null(request.Body["agentId"]);
            Assert.Null(request.Body["api_key"]);
            return FixtureHost.Json("""{"task":{"id":"task-1","status":"running"},"message":{"turnNumber":1}}""");
        }

        HttpResponseMessage Continue(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("continue", (string?)request.Body!["content"]);
            turn = 2;
            return FixtureHost.Json("""{"task":{"id":"task-1","status":"running"},"message":{"turnNumber":2}}""");
        }

        HttpResponseMessage Activity(string path)
        {
            Assert.EndsWith($"fromTurn={turn}&toTurn={turn}", path);
            return FixtureHost.Json("""{"data":[{"toolKey":"fixture tool","input":{"flag":false},"status":"completed"}]}""");
        }
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task AgentContainer_wakes_autonomous_tasks_through_existing_chat_routes(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/tasks/t1" => FixtureHost.Json("""{"id":"t1","agentId":"agent-1","mode":"autonomous","status":"hibernating"}"""),
            "/api/v1/tasks/t1/wake" => Wake(request),
            "/api/v1/tasks/t1/files?limit=100" => FixtureHost.Json("""{"data":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var input = GatewayTests.Request(route, "agentcontainer/agent-1/task", stream);
        var options = new JsonObject { ["taskId"] = "t1", ["future"] = JsonNode.Parse(Future), ["kind"] = "wrong" };
        if (route == Vercel) input["providerMetadata"] = new JsonObject { ["agentcontainer"] = options };
        else input["providerOptions"] = new JsonObject { ["agentcontainer"] = options };
        using var response = await host.PostAsync(route, input.ToJsonString(), Agent, GatewayTests.AnthropicVersion);
        var output = await GatewayTests.Success(response);
        Assert.Contains("task reply", output);
        Assert.Contains("agentcontainer", output);
        Assert.Contains("9007199254740993", output);
        Assert.Single(host.Requests, request => request.Method == "POST");

        static HttpResponseMessage Wake(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("message", (string?)request.Body!["kind"]);
            Assert.NotNull(request.Body["message"]);
            Assert.Null(request.Body["taskId"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), request.Body["future"]));
            return FixtureHost.Json("""
                {"id":"t1","status":"completed","result":"task reply","trace":{"nested":[false,null,0,9007199254740993]}}
                """);
        }
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Vercel, true)]
    public async Task Ellipsis_replays_native_records_on_socket_failure_and_preserves_structured_output(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/sessions" => StartSession(request),
            "/v1/sessions/s1/stream?protocol=6" => new(HttpStatusCode.BadRequest),
            "/v1/sessions/s1/records" => FixtureHost.Json("""
                {"records":[{"id":"r1","feed_seq":1,"kind":"claude_code","payload":{"type":"assistant","message":{"content":[
                 {"type":"thinking","thinking":"reasoning fixture"},{"type":"text","text":"ellipsis reply"},{"type":"tool_use","id":"t1","name":"lookup","input":{"x":[null]}}]}}},
                 {"id":"r2","feed_seq":2,"kind":"claude_code","payload":{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"result fixture"}]}}}]}
                """),
            "/v1/sessions/s1" => FixtureHost.Json("""{"session":{"id":"s1","lifecycle":{"status":"idle"},"api_key":"fixture-ellipsis"}}"""),
            "/v1/sessions/s1/executions" => FixtureHost.Json("""{"executions":[{"execution_index":1,"tokens":{"input":2,"output":5}}]}"""),
            "/v1/sessions/s1/output" => FixtureHost.Json("""{"output":{"nested":[false,null,0,9007199254740993]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(route, "ellipsis/claude_code/claude-fixture", stream);
        var options = new JsonObject { ["future"] = JsonNode.Parse(Future), ["model"] = "wrong", ["authorization"] = "wrong" };
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["ellipsis"] = options };
        else body["ellipsis"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Ellipsis);
        var result = await GatewayTests.Success(response);
        foreach (var value in new[] { "ellipsis reply", "reasoning fixture", "result fixture", "9007199254740993" }) Assert.Contains(value, result);
        Assert.DoesNotContain(Ellipsis.Item2, result);
        Assert.Single(host.Requests, req => req.Path == "/v1/sessions/s1/stream?protocol=6");
        Assert.Single(host.Requests, req => req.Path == "/v1/sessions/s1/records");
        if (stream)
        {
            GatewayTests.AssertNoCustomDataParts(result);
            var metadata = GatewayTests.Part(result, "finish")["messageMetadata"]?["providerMetadata"]?["ellipsis"];
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), metadata?["structured_output"]));
        }
        else
        {
            var parsed = JsonNode.Parse(result)!;
            Assert.Equal(7, (int?)parsed["usage"]?["total_tokens"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), parsed["providerMetadata"]?["ellipsis"]?["structured_output"]));
        }

        static HttpResponseMessage StartSession(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Bearer fixture-ellipsis", request.Headers["Authorization"]);
            Assert.Equal("claude-fixture", (string?)request.Body!["claude_code"]?["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), request.Body["future"]));
            Assert.Null(request.Body["model"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Json("""{"session":{"id":"s1","status":"running"}}""");
        }
    }

    [Fact]
    public async Task Ellipsis_resumes_saved_agent_using_its_receipt_and_reconciles_socket_deltas()
    {
        Uri? loopback = null;
        var opened = 0;
        var socketCount = 0;
        await using var host = await FixtureHost.StartAsync(configure: services =>
        {
            services.AddEllipsis();
            services.AddHttpClient("ellipsis").ConfigurePrimaryHttpMessageHandler(() => new WebSocketTransport(() => loopback!, Reply));
        }, configureApp: app =>
        {
            app.UseWebSockets();
            app.MapGet("/v1/sessions/saved-1/stream", async (HttpContext context) =>
            {
                Assert.Equal("Bearer fixture-ellipsis", context.Request.Headers.Authorization.ToString());
                Assert.Equal("6", context.Request.Query["protocol"].ToString());
                var index = Interlocked.Increment(ref socketCount);
                Assert.Equal(index == 1 ? "" : "1", context.Request.Query["after_seq"].ToString());
                var text = index == 1 ? "first socket reply" : "second socket reply";
                var record = index == 1 ? FirstRecord : SecondRecord;
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var delta = Encoding.UTF8.GetBytes($$$"""{"type":"delta","delta":{"text":"{{{text[..5]}}}"}}""");
                await socket.SendAsync(delta.AsMemory(0, 6), WebSocketMessageType.Text, false, context.RequestAborted);
                await socket.SendAsync(delta.AsMemory(6), WebSocketMessageType.Text, true, context.RequestAborted);
                await socket.SendAsync(Encoding.UTF8.GetBytes($$"""{"type":"records_append","records":[{{record}}]}""").AsMemory(),
                    WebSocketMessageType.Text, true, context.RequestAborted);
                await socket.SendAsync("""{"type":"done"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, context.RequestAborted);
            });
        });
        loopback = host.Client.BaseAddress;

        using var first = await host.PostAsync(Responses, """
            {"model":"ellipsis/agent/saved","input":"start","ellipsis":{"agent_input":{"flag":false,"list":[null]}}}
            """, Ellipsis);
        var start = await Json(first);
        var receipt = Assert.Single(start["output"]!.AsArray(), row => (string?)row?["name"] == "create_ellipsis_session");
        Assert.Equal("first socket reply", (string?)Assert.Single(start["output"]!.AsArray(), row => (string?)row?["type"] == "message")?["content"]?[0]?["text"]);
        var next = new JsonObject { ["model"] = "ellipsis/agent/saved", ["input"] = new JsonArray(receipt!.DeepClone(),
            JsonNode.Parse("""{"role":"user","content":"follow up"}""")) };
        using var second = await host.PostAsync(Responses, next.ToJsonString(), Ellipsis);
        var continued = await Json(second);
        Assert.Equal("second socket reply", (string?)Assert.Single(continued["output"]!.AsArray(), row => (string?)row?["type"] == "message")?["content"]?[0]?["text"]);
        Assert.DoesNotContain("first socket reply", continued.ToJsonString());
        Assert.Equal(2, socketCount);
        Assert.Equal(1, opened);

        async Task<HttpResponseMessage> Reply(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer fixture-ellipsis", request.Headers.Authorization?.ToString());
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1/agents/saved/sessions":
                    Interlocked.Increment(ref opened);
                    var startBody = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Assert.False((bool?)startBody?["input"]?["flag"]);
                    Assert.Null(startBody?["prompt"]);
                    return FixtureHost.Json("""{"session":{"id":"saved-1","status":"running"}}""");
                case "/v1/sessions/saved-1/records":
                    Assert.Equal(1, socketCount); // Only one baseline read before the continuation, not polling.
                    return FixtureHost.Json($$"""{"records":[{{FirstRecord}}]}""");
                case "/v1/sessions/saved-1/messages":
                    var follow = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
                    Assert.Equal("follow up", (string?)follow?["message"]);
                    Assert.NotNull(follow?["idempotency_key"]);
                    return FixtureHost.Json("""{"message":{"id":"m2"}}""");
                case "/v1/sessions/saved-1/executions":
                case "/v1/sessions/saved-1/output":
                    return new(HttpStatusCode.NotFound);
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }

    private const string FirstRecord = """
        {"id":"r1","feed_seq":1,"kind":"codex","payload":{"method":"item/completed","params":{"item":{"type":"agentMessage","text":"first socket reply"}}}}
        """;
    private const string SecondRecord = """
        {"id":"r2","feed_seq":2,"kind":"codex","payload":{"method":"item/completed","params":{"item":{"type":"agentMessage","text":"second socket reply"}}}}
        """;

    private sealed class WebSocketTransport(Func<Uri> loopback, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        : DelegatingHandler(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.ellipsis.dev", request.RequestUri!.Host);
            if (!request.RequestUri.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal)) return reply(request, ct);
            request.RequestUri = new UriBuilder(new Uri(loopback(), request.RequestUri.PathAndQuery)) { Scheme = "ws" }.Uri;
            return base.SendAsync(request, ct);
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream) => FixtureHost.StartAsync(upstream,
        configure: services => services.AddAmazonBedrock().AddAgentContainer().AddEllipsis(),
        configureHost: host => host.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Providers:amazonbedrock:Region"] = "eu-west-1" }),
        additionalHttpClients: ["amazonbedrock", "amazonbedrock-catalog", "agentcontainer", "agentcontainer-transfer", "ellipsis"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
