using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.EasyAgent;
using Streaik.Providers.Incord;

namespace Streaik.Gateway.Tests;

public sealed class EasyAgentIncordTests
{
    private static readonly (string, string) Easy = ("X-EasyAgent-Key", "easy-fixture-secret");
    private static readonly (string, string) Incord = ("X-Incord-Key", "incord-fixture-secret");
    private const string Responses = "/v1/responses";
    private const string Completions = "/v1/chat/completions";
    private const string UiChat = "/api/chat";
    private const string AgentResponsePath = "/easyagent/api/v1/responses";

    // Representative rows from Incord's public catalog, including an alternate owner for the same ID.
    private const string IncordCatalog = """
        {"object":"list","data":[
          {"id":"qwen/qwen3-30b-a3b","object":"model","name":"Qwen: Qwen3 30B A3B","owned_by":"qwen",
           "output_modalities":["text"],"context_length":40960,"max_output_tokens":16384,
           "pricing":{"completion":"0.0000001900","currency":"USD","input_per_mtok_usd":0.05,"output_per_mtok_usd":0.19,"prompt":"0.0000000500"}},
          {"id":"claude-haiku-4-5","object":"model","owned_by":"anthropic","pricing":{"currency":"USD","prompt":"0.0000010000","completion":"0.0000050000"}},
          {"id":"claude-haiku-4-5","object":"model","owned_by":"claude-oauth","pricing":{"currency":"USD","prompt":"0.0000010000","completion":"0.0000050000"}}]}
        """;

    [Fact]
    public async Task Discovery_uses_public_Incord_catalog_and_paginates_private_active_EasyAgent_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/cloud/models" => Catalog(request),
            "/easyagent/api/v1/agents?limit=50&offset=0" => Agent(request, """
                {"data":[{"id":42,"name":"Support Assistant","status":"active","created_at":"2026-05-02T09:14:22Z"},
                         {"id":43,"name":"Archived","status":"archived"}],"total":3,"limit":2,"offset":0,"has_more":true}
                """),
            "/easyagent/api/v1/agents?limit=50&offset=2" => Agent(request, """
                {"data":[{"id":44,"name":"Billing Assistant","status":"active","source":"installed"}],"total":3,"limit":2,"offset":2,"has_more":false}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var catalog = (await Json(anonymous))["data"]!.AsArray();
        Assert.Equal(2, catalog.Count);
        var qwen = Assert.Single(catalog, model => (string?)model!["id"] == "incord/qwen/qwen3-30b-a3b")!;
        Assert.Equal("language", (string?)qwen["type"]);
        Assert.Equal(40960, (int?)qwen["context_window"]);
        Assert.Equal(16384, (int?)qwen["max_tokens"]);
        Assert.Equal(0.00000005m, (decimal?)qwen["pricing"]!["input"]);
        Assert.Equal(0.00000019m, (decimal?)qwen["pricing"]!["output"]);
        Assert.Single(host.Requests);

        using var authenticated = await host.GetAsync("/v1/models", Easy, Incord);
        var all = (await Json(authenticated))["data"]!.AsArray();
        var agents = all.Where(model => ((string)model!["id"]!).StartsWith("easyagent/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "easyagent/42", "easyagent/44" }, agents.Select(model => (string?)model!["id"]));
        Assert.Equal("Support Assistant", (string?)agents[0]!["name"]);
        Assert.Equal("agent", (string?)Assert.Single(agents[0]!["tags"]!.AsArray()));
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task EasyAgent_replays_the_actual_UI_receipt_without_Gateway_state()
    {
        string firstStream;
        await using (var firstHost = await Start(request =>
        {
            AssertAgentTurn(request, 42, "First question", stream: true);
            Assert.Null(request.Body!["conversation_id"]);
            return Events(": keepalive\r\n\r\n", Created,
                Frame("response.tool_call.started", """{"tool":"knowledge_base_query"}"""),
                Frame("response.tool_call.completed", """{"tool":"knowledge_base_query"}"""),
                Frame("response.output_text.delta", """{"delta":"First "}"""),
                Frame("response.output_text.delta", """{"delta":"answer"}"""),
                Frame("response.completed", Completed("First answer")), "data: [DONE]\r\n\r\n");
        }))
        {
            using var first = await firstHost.PostAsync(UiChat, """
                {"model":"easyagent/42","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"First question"}]}]}
                """, Easy, Incord);
            firstStream = await GatewayTests.Success(first);
        }
        var parts = ParseEvents(firstStream);
        Assert.Equal("First answer", string.Concat(parts.Where(p => (string?)p["type"] == "text-delta").Select(p => (string?)p["delta"])));
        Assert.Contains("knowledge_base_query", firstStream);
        var receipt = parts.Single(p => (string?)p["type"] == "tool-output-available" && ((string)p["toolCallId"]!).StartsWith("easyagent-conversation-", StringComparison.Ordinal));
        Assert.Equal("conv_example", (string?)receipt["output"]!["conversation_id"]);

        await using var secondHost = await Start(request =>
        {
            AssertAgentTurn(request, 42, "Next question", stream: true);
            Assert.Equal("conv_example", (string?)request.Body!["conversation_id"]);
            return Events(Created, Frame("response.completed", Completed("Next answer")));
        });
        var input = JsonNode.Parse("""
            {"model":"easyagent/42","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"First question"}]},
             {"id":"a1","role":"assistant","parts":[{"type":"text","text":"First answer"}]},
             {"id":"u2","role":"user","parts":[{"type":"text","text":"Next question"}]}]}
            """)!;
        input["messages"]![1]!["parts"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["toolName"] = "easyagent_conversation",
            ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone()
        });
        using var second = await secondHost.PostAsync(UiChat, input.ToJsonString(), Easy);
        var secondStream = await GatewayTests.Success(second);
        Assert.Equal("Next answer", string.Concat(ParseEvents(secondStream).Where(p => (string?)p["type"] == "text-delta").Select(p => (string?)p["delta"])));
        Assert.Single(secondHost.Requests);

        input["model"] = "easyagent/44";
        using var mismatch = await secondHost.PostAsync(UiChat, input.ToJsonString(), Easy);
        Assert.Contains("belongs to a different agent", await mismatch.Content.ReadAsStringAsync());
        Assert.Single(secondHost.Requests);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Completions)]
    [InlineData("/v1/messages")]
    public async Task EasyAgent_sync_preserves_conversation_receipt_and_credit_usage(string route)
    {
        await using var host = await Start(request =>
        {
            AssertAgentTurn(request, 42, "Hello", stream: false);
            Assert.Null(request.Body!["conversation_id"]);
            return FixtureHost.Json(Completed("Hello back"));
        });
        var body = JsonNode.Parse(route == Responses ? """{"input":"Hello"}"""
            : """{"messages":[{"role":"user","content":"Hello"}],"max_tokens":32}""")!;
        body["model"] = "easyagent/42";
        using var result = await host.PostAsync(route, body.ToJsonString(), Easy);
        var raw = await GatewayTests.Success(result);
        Assert.Contains("Hello back", raw);
        Assert.Contains("conv_example", raw);
        Assert.Contains("easyagent_conversation", raw);
        Assert.Contains("0.0031", raw);
    }

    [Fact]
    public async Task EasyAgent_allows_explicit_storage_opt_out_and_translates_a_documented_image()
    {
        await using var host = await Start(request =>
        {
            AssertAgentTurn(request, 42, "Read this", stream: false, store: false);
            Assert.Null(request.Body!["conversation_id"]);
            Assert.Equal("https://example.com/image.png", (string?)request.Body["images"]![0]!["url"]);
            return FixtureHost.Json("""{"id":"resp_easy","status":"completed","agent_id":42,"conversation_id":null,"output_text":"Read"}""");
        });
        using var result = await host.PostAsync(Responses, """
            {"model":"easyagent/42","input":[{"role":"user","content":[{"type":"input_text","text":"Read this"},
             {"type":"input_image","image_url":"https://example.com/image.png"}]}],"providerOptions":{"easyagent":{"store":false,"agent_id":99}}}
            """, Easy);
        var body = await Json(result);
        Assert.Equal("resp_easy", (string?)body["id"]);
        Assert.Single(body["output"]!.AsArray());
    }

    [Fact]
    public async Task EasyAgent_stream_keeps_authoritative_terminal_text_and_surfaces_errors_without_success()
    {
        await using var host = await Start(request => (string?)request.Body!["input"] switch
        {
            "corrected" => Events(Created, Frame("response.output_text.delta", """{"delta":"Preview"}"""),
                Frame("response.completed", Completed("Corrected final answer"))),
            "error" => Events(Created, Frame("error", """{"error":{"code":"insufficient_credits","message":"Balance exhausted","request_id":"req_fixture"}}"""),
                "data: [DONE]\r\n\r\n"),
            "http error" => FixtureHost.Json("""{"error":{"code":"agent_not_active","message":"Inactive agent"}}""", HttpStatusCode.Forbidden),
            _ => Events(Created, "data: [DONE]\r\n\r\n")
        });
        foreach (var (input, message) in new[] { ("error", "Balance exhausted"), ("early end", "ended before completion") })
        {
            using var result = await host.PostAsync(Responses, $$"""{"model":"easyagent/42","input":"{{input}}","stream":true}""", Easy);
            var wire = await GatewayTests.Success(result);
            Assert.Contains(message, wire);
            Assert.DoesNotContain("event: response.completed", wire);
        }
        using var corrected = await host.PostAsync(Responses, """{"model":"easyagent/42","input":"corrected","stream":true}""", Easy);
        var events = ParseEvents(await GatewayTests.Success(corrected));
        Assert.Equal("Preview", (string?)Assert.Single(events, part => (string?)part["type"] == "response.output_text.delta")["delta"]);
        Assert.Equal("Corrected final answer", (string?)Assert.Single(events, part => (string?)part["type"] == "response.output_text.done")["text"]);
        using var rejected = await host.PostAsync(Responses, """{"model":"easyagent/42","input":"http error"}""", Easy);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Contains("Inactive agent", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Incord_reuses_native_chat_and_embeddings_without_a_new_route()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.incord.ai", request.Host);
            Assert.Equal("Bearer " + Incord.Item2, request.Headers["Authorization"]);
            Assert.DoesNotContain(Easy.Item1, request.Headers.Keys);
            if (request.Path == "/v1/cloud/embeddings")
            {
                Assert.Equal("qwen3-embedding", (string?)request.Body!["model"]);
                Assert.Equal("Embed it", (string?)request.Body["input"]);
                return FixtureHost.Json("""{"object":"list","model":"qwen3-embedding","data":[{"object":"embedding","index":0,"embedding":[0.125,0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}""");
            }
            Assert.Equal("/v1/cloud/chat/completions", request.Path);
            Assert.Equal("qwen/qwen3-30b-a3b", (string?)request.Body!["model"]);
            Assert.Equal(0.2, (double?)request.Body["temperature"]);
            return (bool?)request.Body["stream"] == true
                ? FixtureHost.Sse("""{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":42,"model":"qwen/qwen3-30b-a3b","choices":[{"index":0,"delta":{"content":"Streamed"},"finish_reason":null}]}""",
                    """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":42,"model":"qwen/qwen3-30b-a3b","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""")
                : FixtureHost.Json("""{"id":"chatcmpl-fixture","object":"chat.completion","created":42,"model":"qwen/qwen3-30b-a3b","choices":[{"index":0,"message":{"role":"assistant","content":"Completed"},"finish_reason":"stop"}]}""");
        });
        foreach (var stream in new[] { false, true })
        {
            using var chat = await host.PostAsync(Completions, $$"""
                {"model":"incord/qwen/qwen3-30b-a3b","messages":[{"role":"user","content":"Hello"}],"temperature":0.2,"stream":{{(stream ? "true" : "false")}}}
                """, Easy, Incord);
            Assert.Contains(stream ? "Streamed" : "Completed", await GatewayTests.Success(chat));
        }
        using var embeddings = await host.PostAsync("/v1/embeddings", """{"model":"incord/qwen3-embedding","input":"Embed it"}""", Easy, Incord);
        Assert.Equal(0.125, (double?)(await Json(embeddings))["data"]![0]!["embedding"]![0]);
        Assert.Equal(3, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddEasyAgent().AddIncord(),
            configureHost: builder => builder.Configuration["Providers:incord:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["easyagent", "incord"]);

    private static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.incord.ai", request.Host);
        Assert.DoesNotContain("Authorization", request.Headers.Keys);
        Assert.DoesNotContain(Incord.Item1, request.Headers.Keys);
        Assert.DoesNotContain(Easy.Item1, request.Headers.Keys);
        return FixtureHost.Json(IncordCatalog);
    }

    private static HttpResponseMessage Agent(FixtureHost.UpstreamRequest request, string json)
    {
        AssertAgentAuth(request);
        return FixtureHost.Json(json);
    }

    private static void AssertAgentAuth(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("backend.easyagentforyou.com", request.Host);
        Assert.Equal(Easy.Item2, request.Headers["X-API-Key"]);
        Assert.DoesNotContain("Authorization", request.Headers.Keys);
        Assert.DoesNotContain(Incord.Item1, request.Headers.Keys);
    }

    private static void AssertAgentTurn(FixtureHost.UpstreamRequest request, int agent, string input, bool stream, bool store = true)
    {
        AssertAgentAuth(request);
        Assert.Equal(AgentResponsePath, request.Path);
        Assert.Equal(agent, (int?)request.Body!["agent_id"]);
        Assert.Equal(input, (string?)request.Body["input"]);
        Assert.Equal(stream, (bool?)request.Body["stream"]);
        Assert.Equal(store, (bool?)request.Body["store"]);
    }

    private static string Created => Frame("response.created", """{"id":"resp_easy","status":"in_progress","agent_id":42,"conversation_id":null}""");
    private static string Completed(string text) => new JsonObject
    {
        ["id"] = "resp_easy", ["status"] = "completed", ["agent_id"] = 42, ["conversation_id"] = "conv_example", ["output_text"] = text,
        ["usage"] = new JsonObject { ["credits"] = 0.0031m, ["currency"] = "USD" }
    }.ToJsonString();
    private static string Frame(string name, string json) => $"event: {name}\r\ndata: {json}\r\n\r\n";
    private static HttpResponseMessage Events(params string[] frames) => new(HttpStatusCode.OK)
        { Content = new StringContent(string.Concat(frames), Encoding.UTF8, "text/event-stream") };
    private static JsonNode[] ParseEvents(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
