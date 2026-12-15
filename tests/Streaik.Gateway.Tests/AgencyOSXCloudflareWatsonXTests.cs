using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AgencyOSXCloudflareWatsonXTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string CloudAccount = "abcdef0123456789abcdef0123456789";
    private const string CloudPrefix = $"/client/v4/accounts/{CloudAccount}/ai/v1/";
    private const string WatsonHost = "us-south.ml.cloud.ibm.com";
    private const string WatsonModels = "/ml/v1/foundation_model_specs?version=2024-05-31&filters=function_text_chat&limit=200";
    private const string AgencyReply = """{"chatId":"chat-1","response":"hello","future":{"values":[false,null,0]},"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}""";
    private static readonly (string, string) AgencyKey = ("X-AgencyOSX-Key", "agency-fixture"),
        CloudKey = ("X-Cloudflare-Key", "cloud-fixture"), WatsonKey = ("X-WatsonX-Key", "watson-fixture");

    [Fact]
    public async Task Discovery_is_key_scoped_and_preserves_native_ids_and_pagination()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("app.agencyosx.ai", "/api/v1/agents?limit=100&offset=0") => FixtureHost.Json("""
                {"agents":[{"id":"agent-a","name":"Agency assistant"}],"pagination":{"hasMore":true,"offset":0,"limit":100}}
                """),
            ("app.agencyosx.ai", "/api/v1/agents?limit=100&offset=100") => FixtureHost.Json("""
                {"agents":[{"id":"agent-b","title":"Editor"}],"pagination":{"hasMore":false}}
                """),
            ("api.cloudflare.com", CloudPrefix + "models") => FixtureHost.Json("""
                {"data":[{"id":"@cf/meta/llama-fixture","owned_by":"meta"},{"id":"@cf/baai/bge-base-en-v1.5"}]}
                """),
            ("iam.cloud.ibm.com", "/identity/token") => Iam(request),
            (WatsonHost, WatsonModels) => FixtureHost.Json("""
                {"resources":[{"model_id":"ibm/granite","label":"Granite","provider":"IBM"}],"next":{"href":"?page=2"}}
                """),
            (WatsonHost, "/ml/v1/foundation_model_specs?page=2") => FixtureHost.Json("""
                {"resources":[{"model_id":"vendor/second","short_description":"Page 2"},{"model_id":"ibm/granite"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unconfigured);
        Assert.Empty(host.Requests);

        using var result = await host.GetAsync("/v1/models", AgencyKey, CloudKey, WatsonKey);
        var models = (await Body(result))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("agent", (string?)models["agencyosx/agent-a"]!["tags"]![0]);
        Assert.Equal("Editor", (string?)models["agencyosx/agent-b"]!["description"]);
        Assert.Equal("language", (string?)models["cloudflare/@cf/meta/llama-fixture"]!["type"]);
        Assert.Equal("embedding", (string?)models["cloudflare/@cf/baai/bge-base-en-v1.5"]!["type"]);
        Assert.Equal("IBM", (string?)models["watsonx/ibm/granite"]!["owned_by"]);
        Assert.Equal("Page 2", (string?)models["watsonx/vendor/second"]!["description"]);
        Assert.Equal(6, host.Requests.Count);
        Assert.All(host.Requests.Where(r => r.Host == "app.agencyosx.ai"), r => Assert.Equal("Bearer agency-fixture", r.Headers["Authorization"]));
        Assert.All(host.Requests.Where(r => r.Host == WatsonHost), r => Assert.Equal("Bearer iam-fixture-token", r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("cloudflare", Chat, false)]
    [InlineData("cloudflare", Messages, true)]
    [InlineData("cloudflare", Responses, false)]
    [InlineData("cloudflare", Web, true)]
    [InlineData("watsonx", Chat, true)]
    [InlineData("watsonx", Chat, false)]
    [InlineData("watsonx", Messages, false)]
    [InlineData("watsonx", Responses, true)]
    [InlineData("watsonx", Web, true)]
    public async Task Compatible_text_routes_keep_native_options_and_response_extensions(string provider, string route, bool stream)
    {
        var watson = provider == "watsonx";
        var model = watson ? "ibm/granite" : "@cf/meta/llama-fixture";
        await using var host = await Start(request => request.Host == "iam.cloud.ibm.com" ? Iam(request)
            : watson ? WatsonReply(request) : FixtureHost.Reply(request with { Path = Chat }));
        var request = GatewayTests.Request(route, $"{provider}/{model}", stream);
        var options = JsonNode.Parse("""{"future_option":[false,null,0],"project_id":"project-1","model":"ignored","model_id":"ignored","stream":false,"authorization":"ignored"}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), watson ? WatsonKey : CloudKey, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, r => r.Host != "iam.cloud.ibm.com");
        Assert.Equal(watson ? WatsonHost : "api.cloudflare.com", sent.Host);
        Assert.Equal(watson ? $"/ml/v1/text/{(stream ? "chat_stream" : "chat")}?version=2024-05-31" : CloudPrefix + "chat/completions", sent.Path);
        Assert.Equal(watson ? "Bearer iam-fixture-token" : "Bearer cloud-fixture", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(model, (string?)sent.Body![watson ? "model_id" : "model"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        Assert.Equal("[false,null,0]", sent.Body["future_option"]!.ToJsonString());
        if (watson)
        {
            Assert.Equal("project-1", (string?)sent.Body["project_id"]);
            Assert.Null(sent.Body["model"]);
            Assert.Null(sent.Body["stream"]);
        }
    }

    [Theory]
    [InlineData("@cf/openai/gpt-oss-120b", false, "responses")]
    [InlineData("@cf/openai/gpt-oss-20b", false, "responses")]
    [InlineData("@cf/openai/gpt-oss-120b", true, "chat/completions")]
    public async Task Cloudflare_Responses_uses_the_native_endpoint_only_for_supported_batch_requests(string model, bool stream, string endpoint)
    {
        await using var host = await Start(upstream => FixtureHost.Reply(upstream with { Path = $"/v1/{endpoint}" }));
        var request = GatewayTests.Request(Responses, $"cloudflare/{model}", stream);
        request["cloudflare"] = JsonNode.Parse("""{"future_option":[false,null,0],"model":"ignored","authorization":"ignored"}""");
        using var response = await host.PostAsync(Responses, request.ToJsonString(), CloudKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        if (stream) Assert.Contains("response.completed", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.cloudflare.com", CloudPrefix + endpoint, "Bearer cloud-fixture"),
            (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal("[false,null,0]", sent.Body["future_option"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["cloudflare"]);
        Assert.NotNull(sent.Body[stream ? "messages" : "input"]);
    }

    [Fact]
    public async Task Cloudflare_does_not_fall_back_after_a_native_Responses_error()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":{"message":"Request quota exceeded"}}""", HttpStatusCode.TooManyRequests));
        var request = GatewayTests.Request(Responses, "cloudflare/@cf/openai/gpt-oss-20b", false);
        using var response = await host.PostAsync(Responses, request.ToJsonString(), CloudKey);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(CloudPrefix + "responses", Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Web, true)]
    public async Task Agency_chat_projects_the_text_and_keeps_raw_metadata(string route, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json(AgencyReply));
        var request = GatewayTests.Request(route, "agencyosx/agent-a", stream);
        var options = JsonNode.Parse("""{"chatId":"previous","agentId":"other-agent","message":"overridden","authorization":"ignored","future":[0,null,false]}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { ["agencyosx"] = options };
        else request["agencyosx"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), AgencyKey, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("chat-1", wire);
        Assert.Contains("future", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("app.agencyosx.ai", "/api/v1/chat", "Bearer agency-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal("agent-a", (string?)sent.Body!["agentId"]);
        Assert.Equal("previous", (string?)sent.Body["chatId"]);
        Assert.NotEqual("overridden", (string?)sent.Body["message"]);
        Assert.Equal("[0,null,false]", sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Agency_replays_the_same_agents_receipt_but_rejects_agent_changes(string route)
    {
        await using var host = await Start(_ => FixtureHost.Json(AgencyReply));
        using var first = await host.PostAsync(route, GatewayTests.Request(route, "agencyosx/agent-a", false).ToJsonString(), AgencyKey, GatewayTests.AnthropicVersion);
        var turn = await Body(first);
        var second = GatewayTests.Request(route, "agencyosx/agent-a", false);
        if (route == Responses) second["input"] = new JsonArray(turn["output"]![0]!.DeepClone(),
            JsonNode.Parse("""{"role":"user","content":"continue"}"""));
        else second["messages"] = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = turn["content"]!.DeepClone() },
            JsonNode.Parse("""{"role":"user","content":[{"type":"text","text":"continue"},{"type":"text","text":"please"}]}"""));
        using var continued = await host.PostAsync(route, second.ToJsonString(), AgencyKey, GatewayTests.AnthropicVersion);
        await GatewayTests.Success(continued);
        Assert.Equal("chat-1", (string?)host.Requests.Last().Body!["chatId"]);
        Assert.Equal(route == Messages ? "continue\nplease" : "continue", (string?)host.Requests.Last().Body!["message"]);
        second["model"] = "agencyosx/agent-b";
        using var rejected = await host.PostAsync(route, second.ToJsonString(), AgencyKey, GatewayTests.AnthropicVersion);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Agency_web_chat_replays_the_previous_tool_result()
    {
        await using var host = await Start(_ => FixtureHost.Json(AgencyReply));
        var request = GatewayTests.Request(Web, "agencyosx/agent-a", true);
        using var first = await host.PostAsync(Web, request.ToJsonString(), AgencyKey);
        var wire = await GatewayTests.Success(first);
        var frames = wire.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var call = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available");
        var result = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available");
        request["messages"] = new JsonArray(new JsonObject
        {
            ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = call["toolName"]!.DeepClone(), ["toolCallId"] = call["toolCallId"]!.DeepClone(),
                ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = call["input"]!.DeepClone(),
                ["output"] = result["output"]!.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone()
            })
        }, JsonNode.Parse("""{"id":"followup","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var second = await host.PostAsync(Web, request.ToJsonString(), AgencyKey);
        await GatewayTests.Success(second);
        Assert.Equal("chat-1", (string?)host.Requests.Last().Body!["chatId"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Cloudflare_embeddings_support_both_contracts_with_native_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.cloudflare.com", CloudPrefix + "embeddings", "Bearer cloud-fixture"),
                (request.Host, request.Path, request.Headers["Authorization"]));
            Assert.Equal("@cf/baai/bge-base-en-v1.5", (string?)request.Body!["model"]);
            Assert.True((bool?)request.Body["future_option"]?["enabled"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Json("""{"data":[{"embedding":[0.1,0.2],"index":0}],"usage":{"total_tokens":3},"future_response":{"version":4}}""");
        });
        using var native = await host.PostAsync("/v1/embeddings", """
            {"model":"cloudflare/@cf/baai/bge-base-en-v1.5","input":"text","cloudflare":{"future_option":{"enabled":true},"model":"ignored"}}
            """, CloudKey);
        Assert.Equal("cloudflare/@cf/baai/bge-base-en-v1.5", (string?)(await Body(native))["model"]);
        using var sdk = await host.PostAsync("/api/embeddings", """
            {"model":"cloudflare/@cf/baai/bge-base-en-v1.5","values":["text"],"providerOptions":{"cloudflare":{"future_option":{"enabled":true},"authorization":"ignored"}}}
            """, CloudKey);
        var result = await Body(sdk);
        Assert.Equal(0.1d, (double?)result["embeddings"]![0]![0]);
        Assert.Equal(3, (int?)result["usage"]!["tokens"]);
        Assert.Contains("future_response", result.ToJsonString());
    }

    [Fact]
    public async Task Watson_discovery_does_not_forward_its_bearer_token_to_another_origin()
    {
        await using var host = await Start(request => request.Host == "iam.cloud.ibm.com" ? Iam(request) : FixtureHost.Json("""
            {"resources":[],"next":{"href":"https://other.example/model-page"}}
            """));
        using var response = await host.GetAsync("/v1/models", WatsonKey);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Contains(r.Host, new[] { "iam.cloud.ibm.com", WatsonHost }));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddAgencyOSX().AddCloudflare().AddWatsonX(),
            configureHost: host => host.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Providers:cloudflare:AccountId"] = CloudAccount, ["Providers:watsonx:Endpoint"] = $"https://{WatsonHost}/"
            }), additionalHttpClients: ["agencyosx", "cloudflare", "watsonx", "watsonx-iam"]);

    private static HttpResponseMessage Iam(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal(("POST", "/identity/token"), (request.Method, request.Path));
        Assert.Contains("apikey=watson-fixture", request.RawBody);
        Assert.Contains("grant_type=urn%3Aibm%3Aparams%3Aoauth%3Agrant-type%3Aapikey", request.RawBody);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json("""{"access_token":"iam-fixture-token"}""");
    }

    private static HttpResponseMessage WatsonReply(FixtureHost.UpstreamRequest request) => request.Stream ? FixtureHost.Sse("""
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model_id":"ibm/granite","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"future_response":{"version":4}}
        """) : FixtureHost.Json("""
        {"id":"chat_1","object":"chat.completion","created":1,"model_id":"ibm/granite","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future_response":{"version":4}}
        """);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
