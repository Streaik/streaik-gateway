using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Streaik.Providers.OrqAgentRuntime;

namespace Streaik.Gateway.Tests;

public sealed class PaulShengsuanyunOrqTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private static (string, string) Key(string id) => ($"x-{id}-key", $"{id}-fixture-key");

    [Fact]
    public async Task Discovery_uses_the_native_catalogs_and_keeps_model_information()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.fatherpaulai.com" => FixtureHost.Json("""{"data":[{"id":"vendor/paul","owned_by":"fatherpaul"}]}"""),
            "router.shengsuanyun.com" => FixtureHost.Json("""{"data":[{"id":"vendor/sheng","company":"Vendor","name":"Display Name","description":"About","context_window":32768,"max_tokens":1024}]}"""),
            "api.orq.ai" when !request.Path.Contains("starting_after=") => FixtureHost.Json("""
                {"has_more":true,"data":[{"id":"d1","key":"chat/team","description":"Team agent","created":"2026-01-01T00:00:00Z","prompt_config":{"model_type":"chat"}},
                {"id":"cursor/space +","key":"vector","prompt_config":{"model_type":"embedding"}}]}
                """),
            "api.orq.ai" => FixtureHost.Json("""{"has_more":false,"data":[{"id":"d3","key":"vision","prompt_config":{"model_type":"vision"}}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", Key("paul"), Key("orqagentruntime"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("fatherpaul", (string?)models["paul/vendor/paul"]!["owned_by"]);
        Assert.Equal("language", (string?)models["paul/vendor/paul"]!["type"]);
        var sheng = models["shengsuanyun/vendor/sheng"]!;
        Assert.Equal("Display Name", (string?)sheng["name"]);
        Assert.Equal("About", (string?)sheng["description"]);
        Assert.Equal("Vendor", (string?)sheng["owned_by"]);
        Assert.Equal(32768, (int)sheng["context_window"]!);
        Assert.Equal(1024, (int)sheng["max_tokens"]!);
        Assert.Contains(models["orqagentruntime/chat/team"]!["tags"]!.AsArray(), value => (string?)value == "agent");
        Assert.Contains("orqagentruntime/vision", models.Keys);
        Assert.DoesNotContain("orqagentruntime/vector", models.Keys);
        var paul = Assert.Single(host.Requests, request => request.Host == "api.fatherpaulai.com");
        Assert.Equal("/v1/models", paul.Path);
        Assert.Equal("Bearer paul-fixture-key", paul.Headers["Authorization"]);
        var publicCatalog = Assert.Single(host.Requests, request => request.Host == "router.shengsuanyun.com");
        Assert.Equal("/api/v1/models", publicCatalog.Path);
        Assert.DoesNotContain("Authorization", publicCatalog.Headers);
        Assert.Contains(host.Requests, request => request.Path == "/v2/deployments?limit=50&starting_after=cursor%2Fspace%20%2B");
        Assert.All(host.Requests.Where(request => request.Host == "api.orq.ai"), request => Assert.Equal("Bearer orqagentruntime-fixture-key", request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Shengsuanyun_discovery_requires_a_key_unless_the_host_opts_in()
    {
        await using var host = await Start(request => request.Host == "router.shengsuanyun.com"
            ? FixtureHost.Json("""{"data":[{"id":"vendor/sheng"}]}""") : throw new InvalidOperationException(request.Host), keyless: false);
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(unkeyed))!["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Key("shengsuanyun"));
        var row = Assert.Single(JsonNode.Parse(await GatewayTests.Success(keyed))!["data"]!.AsArray());
        Assert.Equal("shengsuanyun/vendor/sheng", (string?)row!["id"]);
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests).Headers);
    }

    [Theory]
    [InlineData("paul", Chat, false)]
    [InlineData("paul", Chat, true)]
    [InlineData("paul", Responses, true)]
    [InlineData("paul", Messages, false)]
    [InlineData("paul", Vercel, true)]
    [InlineData("shengsuanyun", Chat, false)]
    [InlineData("shengsuanyun", Chat, true)]
    [InlineData("shengsuanyun", Responses, false)]
    [InlineData("shengsuanyun", Messages, true)]
    [InlineData("shengsuanyun", Vercel, true)]
    public async Task Compatible_chat_preserves_options_and_reply_extensions(string provider, string route, bool stream)
    {
        await using var host = await Start(sent => sent.Stream ? FixtureHost.Sse(
            """{"id":"chat-test","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{"role":"assistant","content":"answer"},"finish_reason":null}]}""",
            """{"id":"chat-test","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"native_result":{"nested":[null,false]}}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chat-test","created":1,"model":"vendor/Chat","choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"native_result":{"nested":[null,false]}}"""));
        var input = GatewayTests.Request(route, $"{provider}/vendor/Chat", stream);
        var options = JsonNode.Parse("""{"native_option":{"nested":[null,false,0]},"model":"other","stream":"other","authorization":"other","messages":[]}""");
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["ignored"] = true } };
        else input[provider] = options;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider));
        var text = await GatewayTests.Success(response);
        Assert.Contains("answer", text);
        Assert.Contains("native_result", text);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "paul" ? "api.fatherpaulai.com" : "router.shengsuanyun.com", sent.Host);
        Assert.Equal(provider == "paul" ? "/v1/chat/completions" : "/api/v1/chat/completions", sent.Path);
        Assert.Equal($"Bearer {provider}-fixture-key", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Chat", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("[null,false,0]", sent.Body["native_option"]!["nested"]!.ToJsonString());
        Assert.Single(sent.Body["messages"]!.AsArray());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["ignored"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Orq_uses_the_native_invoke_route_and_preserves_wire_metadata(string route, bool stream)
    {
        await using var host = await Start(OrqCompletion);
        var input = GatewayTests.Request(route, "orqagentruntime/team/Deploy", stream);
        var options = JsonNode.Parse("""{"key":"wrong","stream":"wrong","authorization":"wrong","messages":[],"invoke_options":{"include_retrievals":false,"future":[null,0]},"future":{"flag":false,"array":[null,0]}}""");
        if (route == Vercel) input["providerMetadata"] = new JsonObject { ["orqagentruntime"] = options };
        else input["orqagentruntime"] = options;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("orqagentruntime"));
        var text = await GatewayTests.Success(response);
        Assert.Contains(stream ? "world" : "hello world", text);
        Assert.Contains("native_extension", text);
        Assert.DoesNotContain("do-not-return", text);
        if (route == Vercel)
        {
            Assert.Contains("source-document", text);
            Assert.Contains("Guide.pdf (page 3)", text);
            Assert.Contains("reasoning-delta", text);
            Assert.Contains("thread-42", text);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.orq.ai", sent.Host);
        Assert.Equal("/v2/deployments/invoke", sent.Path);
        Assert.Equal("Bearer orqagentruntime-fixture-key", sent.Headers["Authorization"]);
        Assert.Equal("team/Deploy", (string?)sent.Body!["key"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Single(sent.Body["messages"]!.AsArray());
        Assert.Equal("[null,0]", sent.Body["future"]!["array"]!.ToJsonString());
        Assert.False((bool)sent.Body["invoke_options"]!["include_retrievals"]!);
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task Orq_streams_tool_arguments_once_and_accepts_tool_results_with_native_thread_options()
    {
        await using var host = await Start(request => request.Stream ? FixtureHost.Sse(
            """{"id":"turn-tools","choices":[{"index":0,"message":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"lookup","arguments":"{\"x\":"}}]}}]}""",
            """{"id":"turn-tools","is_final":true,"thread":{"id":"thread-42"},"choices":[{"index":0,"finish_reason":"tool_calls","message":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"lookup","arguments":"{\"x\":1}"}}]}}]}""")
            : OrqCompletion(request));
        using var response = await host.PostAsync(Responses, """
            {"model":"orqagentruntime/team/Deploy","input":"test","stream":true,"temperature":0.4,"tool_choice":"required",
             "tools":[{"type":"function","name":"lookup","parameters":{"type":"object","properties":{"x":{"type":"number"}},"required":["x"]}}],
             "orqagentruntime":{"extra_params":{"temperature":0.8,"option":[null,false]}}}
            """, Key("orqagentruntime"));
        var parts = Events(await GatewayTests.Success(response));
        Assert.Equal(["{\"x\":", "1}"], parts.Where(part => (string?)part["type"] == "response.function_call_arguments.delta").Select(part => (string?)part["delta"]));
        var result = Assert.Single(parts, part => (string?)part["type"] == "response.completed")["response"]!;
        Assert.Equal("thread-42", (string?)result["providerMetadata"]!["orqagentruntime"]!["thread"]!["id"]);
        var request = Assert.Single(host.Requests).Body!;
        Assert.Equal("lookup", (string?)request["extra_params"]!["tools"]![0]!["function"]!["name"]);
        Assert.Equal(0.4, (double)request["extra_params"]!["temperature"]!);
        Assert.Equal("[null,false]", request["extra_params"]!["option"]!.ToJsonString());

        using var replay = await host.PostAsync(Responses, """
            {"model":"orqagentruntime/team/Deploy","input":[{"type":"function_call","call_id":"call_a","name":"lookup","arguments":"{\"x\":1}"},
             {"type":"function_call_output","call_id":"call_a","output":"found"}],"providerOptions":{"orqagentruntime":{"thread":{"id":"thread-42"}}}}
            """, Key("orqagentruntime"));
        await GatewayTests.Success(replay);
        var sent = host.Requests.Last().Body!;
        Assert.Equal("thread-42", (string?)sent["thread"]!["id"]);
        Assert.Equal("call_a", (string?)sent["messages"]![0]!["tool_calls"]![0]!["id"]);
        Assert.Equal("tool", (string?)sent["messages"]![1]!["role"]);
        Assert.Equal("found", (string?)sent["messages"]![1]!["content"]);
    }

    [Theory]
    [InlineData("team/Deploy", false, "thread-42")]
    [InlineData("team/Deploy", true, null)]
    [InlineData("other", false, null)]
    public async Task Vercel_replays_only_same_deployment_thread_unless_client_overrides(string deployment, bool clear, string? expected)
    {
        await using var host = await Start(OrqCompletion);
        using var first = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "orqagentruntime/team/Deploy", true).ToJsonString(), Key("orqagentruntime"));
        var events = Events(await GatewayTests.Success(first));
        var finalMetadata = Assert.Single(events, part => (string?)part["type"] == "finish")["messageMetadata"]!;
        var reasoning = Assert.Single(events, part => (string?)part["type"] == "reasoning-end")["providerMetadata"]!;
        var next = GatewayTests.Request(Vercel, $"orqagentruntime/{deployment}", true);
        next["messages"]!.AsArray().Insert(0, new JsonObject { ["id"] = "history", ["role"] = "assistant", ["metadata"] = finalMetadata.DeepClone(),
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "reasoning", ["text"] = "consider", ["providerMetadata"] = reasoning.DeepClone() },
                new JsonObject { ["type"] = "text", ["text"] = "previous response" }) });
        if (clear) next["providerMetadata"] = JsonNode.Parse("""{"orqagentruntime":{"thread":null}}""");
        using var second = await host.PostAsync(Vercel, next.ToJsonString(), Key("orqagentruntime"));
        await GatewayTests.Success(second);
        Assert.Equal(expected, (string?)host.Requests.Last().Body!["thread"]?["id"]);
        Assert.Equal(deployment == "team/Deploy" ? "signed" : null, (string?)host.Requests.Last().Body!["messages"]![0]!["reasoning_signature"]);
    }

    [Fact]
    public async Task Orq_failure_does_not_retry_or_expose_credentials()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":{"message":"invalid orqagentruntime-fixture-key"}}""", HttpStatusCode.TooManyRequests));
        using var response = await host.PostAsync(Responses, """{"model":"orqagentruntime/dep","input":"hello"}""", Key("orqagentruntime"));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.DoesNotContain("orqagentruntime-fixture-key", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage OrqCompletion(FixtureHost.UpstreamRequest request)
    {
        const string final = """
            {"id":"turn-1","created":"2026-01-01T00:00:00Z","is_final":true,"model":"backend","thread":{"id":"thread-42"},
             "choices":[{"index":0,"message":{"role":"assistant","content":"hello world","reasoning":"consider","reasoning_signature":"signed"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12},"native_extension":{"nested":[null,0,false],"api_key":"do-not-return"},
             "retrievals":[{"id":"source-1","document":"reference","metadata":{"file_name":"Guide.pdf","file_type":"pdf","page_number":3}}]}
            """;
        return request.Stream ? FixtureHost.Sse("""{"id":"turn-1","choices":[{"index":0,"message":{"role":"assistant","content":"hello ","reasoning":"consider"}}]}""", JsonNode.Parse(final)!.ToJsonString())
            : FixtureHost.Json(final);
    }

    private static JsonNode[] Events(string stream) => stream.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool keyless = true)
        => FixtureHost.StartAsync(reply, services => services.AddPaul().AddShengsuanyun().AddOrqAgentRuntime(),
            configureHost: builder => { if (keyless) builder.Configuration["Providers:shengsuanyun:AllowKeylessModelListing"] = "true"; },
            additionalHttpClients: ["paul", "shengsuanyun", "orqagentruntime"]);
}
