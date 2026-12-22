using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Vercel.Security;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class NimblesiteTests
{
    private const string Model = "nimblesite/site-config", Acp = "/api/v1/acp/site-config", Config = "/api/v1/configs/site-config";
    private static readonly (string, string) Key = ("X-Nimblesite-Key", "nimble-fixture-key");
    private static readonly (string, string) Other = (Key.Item1, "other-nimble-key");
    private const string Initialized = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{}}}}}""";
    private const string Created = """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"stored-session"}}""";
    private const string Resumed = """{"jsonrpc":"2.0","id":2,"result":{}}""";
    private const string Finished = """
        {"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn","_meta":{"nap":{"messageId":"native-message","estimatedInputTokens":8,"estimatedOutputTokens":3}}}}
        """;
    private const string ClientCall = """
        {"jsonrpc":"2.0","id":"native-callback","method":"_nap/client_tools","params":{"sessionId":"stored-session","toolCalls":[
          {"sessionUpdate":"tool_call","toolCallId":"native-call","title":"Look up number","status":"pending","rawInput":{"field":"phone"},
           "_meta":{"nap":{"toolName":"lookup","executionTarget":"client"}}}]}}
        """;

    [Fact]
    public async Task Discovery_does_not_share_agent_configurations_between_keys()
    {
        await using var host = await Start(request => request.Path != "/api/v1/configs" ? throw new InvalidOperationException(request.Path)
            : request.Headers["X-API-Key"] == Key.Item2 ? FixtureHost.Json("""{"configs":[{"id":"site-config","name":"Site editor"},{"id":"other-config","name":"Other"}]}""")
            : FixtureHost.Json("""{"configs":[{"id":"tenant-config","name":"Tenant agent"}]}"""));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("nimblesite/", await GatewayTests.Success(anonymous));
        using var first = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await GatewayTests.Success(first))!["data"]!.AsArray();
        var entry = Assert.Single(models, node => (string?)node?["id"] == Model)!;
        Assert.Equal("Site editor", (string?)entry["name"]);
        Assert.Equal("agent", (string?)Assert.Single(entry["tags"]!.AsArray()));
        Assert.Contains(models, node => (string?)node?["id"] == "nimblesite/other-config");
        using var second = await host.GetAsync("/v1/models", Other);
        var result = await GatewayTests.Success(second);
        Assert.Contains("nimblesite/tenant-config", result);
        Assert.DoesNotContain(Model, result);
        Assert.Equal(2, host.Requests.Count(request => request.Path == "/api/v1/configs"));
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/responses")]
    public async Task Streams_ACP_through_existing_chat_contracts(string route)
    {
        await using var host = await Start(request => ReplyDirect(request, FixtureHost.Sse(Chunk("One "), Chunk("two"), Finished)));
        var request = route switch
        {
            "/api/chat" => """{"model":"nimblesite/site-config","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}""",
            "/v1/responses" => """{"model":"nimblesite/site-config","input":"Hello","stream":true}""",
            _ => """{"model":"nimblesite/site-config","messages":[{"role":"user","content":"Hello"}],"max_tokens":100,"stream":true}"""
        };
        using var response = await host.PostAsync(route, request, Key);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("One ", stream);
        Assert.Contains("two", stream);
        Assert.Contains("nimblesite_session", stream);
        Assert.DoesNotContain(Key.Item2, stream);
        var sent = Assert.Single(host.Requests, request => (string?)request.Body?["method"] == "session/prompt");
        Assert.Equal("provider-manifest", (string?)sent.Body?["params"]?["_meta"]?["nap"]?["toolManifestSha256"]);
        Assert.Equal("Hello", (string?)sent.Body?["params"]?["prompt"]?[0]?["text"]);
        Assert.All(host.Requests, request => Assert.Equal(Key.Item2, request.Headers["X-API-Key"]));
    }

    [Fact]
    public async Task Client_tools_resume_on_the_original_connection_then_next_turn_resumes_the_stored_session()
    {
        var listeners = 0;
        var connections = 0;
        await using var host = await Start(request =>
        {
            if (request.Path == Config) return Configuration();
            Assert.Equal(Acp, request.Path);
            if ((string?)request.Body?["method"] == "initialize")
            {
                var response = FixtureHost.Json(Initialized);
                response.Headers.Add("Acp-Connection-Id", $"conn-{++connections}");
                response.Headers.Add("Set-Cookie", $"affinity=route{connections}; Path=/api/v1/acp; Secure; HttpOnly");
                Assert.Equal(connections == 1, (bool?)request.Body?["params"]?["clientCapabilities"]?["_meta"]?["nap"]?["clientTools"]);
                return response;
            }
            Assert.Equal($"conn-{connections}", request.Headers["Acp-Connection-Id"]);
            Assert.Contains($"affinity=route{connections}", request.Headers["Cookie"]);
            if (request.Method == "GET")
            {
                if (listeners == 0 || listeners == 3) Assert.False(request.Headers.ContainsKey("Acp-Session-Id"));
                else Assert.Equal("stored-session", request.Headers["Acp-Session-Id"]);
                return listeners++ switch
                {
                    0 => FixtureHost.Sse(Created), 1 => FixtureHost.Sse(JsonNode.Parse(ClientCall)!.ToJsonString()),
                    2 => FixtureHost.Sse(Chunk("Result accepted"), Finished), 3 => FixtureHost.Sse(Resumed),
                    _ => FixtureHost.Sse(Chunk("Same conversation"), Finished)
                };
            }
            if (request.Body?["result"] is { } result)
            {
                Assert.Equal("conn-1", request.Headers["Acp-Connection-Id"]);
                Assert.Equal("native-callback", (string?)request.Body["id"]);
                var tool = Assert.Single(result["results"]!.AsArray())!;
                Assert.Equal("native-call", (string?)tool["toolCallId"]);
                Assert.Equal("completed", (string?)tool["status"]);
                Assert.Equal("555", (string?)tool["rawOutput"]?["phone"]);
            }
            return new(HttpStatusCode.Accepted);
        });

        using var first = await host.PostAsync("/v1/responses", """
            {"model":"nimblesite/site-config","input":"Find it","tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}],
             "nimblesite":{"_meta":{"nap":{"toolManifestSha256":"client-pinned","seedResults":[{"toolCallId":"seed","status":"completed","rawOutput":"ok","_meta":{"nap":{"toolName":"lookup"}}}]}}}}
            """, Key);
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, $"{(int)first.StatusCode}: {firstBody}; ACP exchange: "
            + string.Join(", ", host.Requests.Select(request => $"{request.Method} {request.Path} {(string?)request.Body?["method"]}")));
        var initial = JsonNode.Parse(firstBody)!;
        var receipt = FindReceipt(initial);
        var call = Assert.Single(initial["output"]!.AsArray(), item => (string?)item?["type"] == "function_call")!;
        Assert.Equal("native-call", (string?)call["call_id"]);
        Assert.Equal("lookup", (string?)call["name"]);
        var prompt = Assert.Single(host.Requests, request => (string?)request.Body?["method"] == "session/prompt").Body;
        Assert.Equal("client-pinned", (string?)prompt?["params"]?["_meta"]?["nap"]?["toolManifestSha256"]);
        Assert.Equal("seed", (string?)prompt?["params"]?["_meta"]?["nap"]?["seedResults"]?[0]?["toolCallId"]);

        var result = JsonNode.Parse("""{"type":"function_call_output","call_id":"native-call","output":{"phone":"555"}}""")!;
        using var missing = await host.PostAsync("/v1/responses", Payload(receipt).ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        using var stolen = await host.PostAsync("/v1/responses", Payload(receipt, result).ToJsonString(), Other);
        Assert.Equal(HttpStatusCode.Forbidden, stolen.StatusCode);
        using var completed = await host.PostAsync("/v1/responses", Payload(receipt, result).ToJsonString(), Key);
        var answer = JsonNode.Parse(await GatewayTests.Success(completed))!;
        Assert.Equal(11, (int?)answer["usage"]?["total_tokens"]);
        Assert.Contains("Result accepted", answer.ToJsonString());
        Assert.Equal(1, connections);

        var next = Payload(FindReceipt(answer), JsonNode.Parse("""{"role":"user","content":"Next turn"}""")!);
        using var continued = await host.PostAsync("/v1/responses", next.ToJsonString(), Key);
        Assert.Contains("Same conversation", await GatewayTests.Success(continued));
        Assert.Single(host.Requests, request => (string?)request.Body?["method"] == "session/new");
        Assert.Single(host.Requests, request => (string?)request.Body?["method"] == "session/resume");
        Assert.Equal(2, host.Requests.Count(request => (string?)request.Body?["method"] == "session/prompt"));
    }

    [Fact]
    public async Task Chat_replays_an_approved_client_result_as_raw_JSON()
    {
        var listeners = 0;
        await using var host = await Start(request =>
        {
            if (request.Path == Config) return Configuration();
            if ((string?)request.Body?["method"] == "initialize")
            {
                var response = FixtureHost.Json(Initialized);
                response.Headers.Add("Acp-Connection-Id", "chat-connection");
                return response;
            }
            if (request.Method == "GET") return listeners++ switch
            {
                0 => FixtureHost.Sse(Created), 1 => FixtureHost.Sse(JsonNode.Parse(ClientCall)!.ToJsonString()),
                _ => FixtureHost.Sse(Chunk("Tool complete"), Finished)
            };
            if (request.Body?["result"] is { } result)
            {
                Assert.Equal("chat-connection", request.Headers["Acp-Connection-Id"]);
                Assert.Equal("native-callback", (string?)request.Body["id"]);
                var tool = Assert.Single(result["results"]!.AsArray())!;
                Assert.Equal("completed", (string?)tool["status"]);
                Assert.Equal("555", (string?)tool["rawOutput"]?["phone"]);
            }
            return new(HttpStatusCode.Accepted);
        });
        var payload = JsonNode.Parse("""
            {"model":"nimblesite/site-config","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "tools":[{"name":"lookup","inputSchema":{"type":"object"}}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", payload.ToJsonString(), Key);
        var frames = (await GatewayTests.Success(first)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var call = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available" && (string?)frame["toolCallId"] == "native-call");
        var approval = Assert.Single(frames, frame => (string?)frame["type"] == "tool-approval-request");
        var receipt = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available" && (bool?)frame["providerExecuted"] == true);
        payload["messages"]!.AsArray().Add(new JsonObject { ["id"] = "reply", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "nimblesite_session", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(),
                ["providerExecuted"] = true, ["state"] = "output-available", ["output"] = receipt["output"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = "native-call", ["input"] = call["input"]!.DeepClone(),
                ["state"] = "output-available", ["output"] = new JsonObject { ["phone"] = "555" }, ["approval"] = new JsonObject
                { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true, ["signature"] = approval["signature"]!.DeepClone() } }) });
        using var second = await host.PostAsync("/api/chat", payload.ToJsonString(), Key);
        Assert.Contains("Tool complete", await GatewayTests.Success(second));
        Assert.Single(host.Requests, request => request.Body?["result"] is not null);
        Assert.Single(host.Requests, request => (string?)request.Body?["method"] == "session/prompt");
    }

    [Fact]
    public async Task Prepaid_failure_uses_the_JSON_RPC_status_even_when_streaming()
    {
        await using var host = await Start(request => ReplyDirect(request, FixtureHost.Sse("""
            {"jsonrpc":"2.0","id":3,"error":{"code":-32000,"message":"Insufficient credit","data":{"status":402,"code":"insufficient_credit"}}}
            """)));
        using var response = await host.PostAsync("/v1/responses", """{"model":"nimblesite/site-config","input":"Hello","stream":true}""", Key);
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains("Insufficient credit", await response.Content.ReadAsStringAsync());
    }

    private static JsonObject Payload(params JsonNode[] items) => new() { ["model"] = Model, ["input"] = new JsonArray(items.Select(item => item.DeepClone()).ToArray()) };
    private static JsonNode FindReceipt(JsonNode response) => Assert.Single(response["output"]!.AsArray(), item => (string?)item?["name"] == "nimblesite_session")!;
    private static string Chunk(string text) => System.Text.Json.JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "session/update",
        @params = new { sessionId = "stored-session", update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } } } });
    private static HttpResponseMessage Configuration() => FixtureHost.Json("""{"id":"site-config","name":"Site editor","tool_contract_sha256":"provider-manifest"}""");
    private static HttpResponseMessage ReplyDirect(FixtureHost.UpstreamRequest request, HttpResponseMessage prompt) => request.Path == Config ? Configuration()
        : (string?)request.Body?["method"] switch
        {
            "initialize" => FixtureHost.Json(Initialized), "session/new" => FixtureHost.Json(Created), "session/prompt" => prompt,
            _ => throw new InvalidOperationException(request.Path)
        };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddNimblesite().AddStreaikReferences()
            .AddSingleton(new ToolApprovalSigner("nimblesite-integration-test-signer")), additionalHttpClients: ["nimblesite"]);
}
