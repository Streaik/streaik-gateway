using System.Text.Json.Nodes;
using Streaik.Providers.HarnessRouter;
using Streaik.Providers.LLMStats;
using Streaik.Providers.Osiris;

namespace Streaik.Gateway.Tests;

public sealed class LLMStatsOsirisHarnessRouterTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string HarnessPath = "/claude-code/v1/responses", HarnessModel = "harnessrouter/claude-code/vendor/Model";
    private const string Receipt = "create_harnessrouter_session";
    private const string Future = """{"nested":[false,0,null,9007199254740993]}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Models_preserve_provider_auth_aliases_limits_and_token_rates(bool bare)
    {
        const string rows = """[{"id":"vendor/Model","display_name":"LLM Test","organization_name":"Vendor","context_length":32000,"input_price":2,"output_price":5}]""";
        await using var host = await Start(request => request.Host switch
        {
            "gateway.llm-stats.com" => FixtureHost.Json(bare ? rows : $$"""{"data":{{rows}}}"""),
            "ai.osiris-code.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor","max_tokens":64000,"max_output_tokens":8192}]}"""),
            "api.harnessrouter.ai" => FixtureHost.Json("""{"backends":{"claude":{"default":"vendor/Model","models":[{"id":"vendor/Model","name":"Model"},"other"]}}}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("harnessrouter/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("llmstats"), Key("osiris"), Key("harnessrouter"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        var llm = models["llmstats/vendor/Model"]!;
        Assert.Equal("LLM Test", (string?)llm["name"]);
        Assert.Equal("Vendor", (string?)llm["owned_by"]);
        Assert.Equal(32000, (int?)llm["context_window"]);
        Assert.Equal(0.000002m, (decimal?)llm["pricing"]!["input"]);
        Assert.Equal(0.000005m, (decimal?)llm["pricing"]!["output"]);
        var osiris = models["osiris/vendor/Model"]!;
        Assert.Equal(64000, (int?)osiris["context_window"]);
        Assert.Equal(8192, (int?)osiris["max_tokens"]);
        foreach (var model in new[] { "harnessrouter/claude-code", HarnessModel, "harnessrouter/claude-code/other" })
            Assert.Contains("agent", models[model]!["tags"]!.ToJsonString());
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
        Assert.False(host.Requests.Single(r => r.Host == "gateway.llm-stats.com").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer fixture-osiris", host.Requests.Single(r => r.Host == "ai.osiris-code.com").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-harnessrouter", host.Requests.Single(r => r.Host == "api.harnessrouter.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("llmstats", Chat, Chat, false)]
    [InlineData("llmstats", Chat, Chat, true)]
    [InlineData("llmstats", Responses, Chat, true)]
    [InlineData("llmstats", Messages, Chat, false)]
    [InlineData("llmstats", Web, Chat, true)]
    [InlineData("osiris", Chat, Chat, false)]
    [InlineData("osiris", Responses, Responses, false)]
    [InlineData("osiris", Responses, Responses, true)]
    [InlineData("osiris", Messages, Messages, false)]
    [InlineData("osiris", Messages, Messages, true)]
    [InlineData("osiris", Web, Chat, true)]
    public async Task Compatible_routes_forward_native_json_and_keep_route_controls(string provider, string route, string endpoint, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        body[route == Web ? "providerMetadata" : "providerOptions"] = Options(provider);
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Equal(stream, response.Content.Headers.ContentType?.MediaType == "text/event-stream");
        if (route != Web) Assert.Contains("future_", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "osiris" ? "ai.osiris-code.com" : "gateway.llm-stats.com", sent.Host);
        Assert.Equal(endpoint, sent.Path);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        if (endpoint == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        CheckOptions(sent.Body, provider);
    }

    [Fact]
    public async Task LLMStats_responses_bridge_forwards_vision_and_structured_output_to_the_selected_model()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"llmstats/vendor/Model","input":[{"role":"user","content":[{"type":"input_text","text":"describe this"},
              {"type":"input_image","image_url":"https://example.test/input.png","detail":"low"}]}],
              "text":{"format":{"type":"json_schema","name":"description","schema":{"type":"object","properties":{"caption":{"type":"string"}}}}}}
            """, Key("llmstats"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("https://example.test/input.png", (string?)sent.Body!["messages"]![0]!["content"]![1]!["image_url"]!["url"]);
        Assert.Equal("description", (string?)sent.Body["response_format"]!["json_schema"]!["name"]);
    }

    [Theory]
    [InlineData(Chat, false, false)]
    [InlineData(Chat, true, true)]
    [InlineData(Messages, false, true)]
    [InlineData(Messages, true, true)]
    [InlineData(Responses, false, true)]
    [InlineData(Responses, true, true)]
    [InlineData(Web, true, true)]
    public async Task Harness_turns_keep_provider_activity_metadata_and_auth(string route, bool stream, bool explicitBackend)
    {
        await using var host = await Start(request => HarnessReply(request));
        var model = explicitBackend ? HarnessModel : "harnessrouter/claude-code";
        var body = GatewayTests.Request(route, model, stream);
        body[route == Web ? "providerMetadata" : "providerOptions"] = Options("harnessrouter");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("harnessrouter"), ("Idempotency-Key", "one-turn"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("response-1", wire);
        Assert.Contains("shell_command", wire);
        Assert.Contains("session-1", wire);
        Assert.DoesNotContain("returned-credential", wire);
        if (route == Web)
        {
            var parts = GatewayTests.StreamParts(wire).ToArray();
            var opened = Array.FindIndex(parts, part => (string?)part["type"] == "tool-input-start" && (string?)part["toolName"] == "shell_command");
            Assert.True(opened >= 0 && opened < Array.FindIndex(parts, part => (string?)part["type"] == "text-delta"));
            Assert.Equal("hello", string.Concat(parts.Where(part => (string?)part["type"] == "text-delta").Select(part => (string?)part["delta"])));
        }
        Assert.Equal(stream, response.Content.Headers.ContentType?.MediaType == "text/event-stream");
        var sent = Assert.Single(host.Requests);
        Assert.Equal(HarnessPath, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("Bearer fixture-harnessrouter", sent.Headers["Authorization"]);
        Assert.Equal("one-turn", sent.Headers["Idempotency-Key"]);
        Assert.Equal("hello", (string?)sent.Body!["input"]);
        Assert.Equal(explicitBackend ? "vendor/Model" : null, (string?)sent.Body["model"]);
        CheckOptions(sent.Body, "harnessrouter");
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    [InlineData(Web)]
    public async Task Harness_replays_receipt_in_a_fresh_gateway(string route)
    {
        var next = GatewayTests.Request(route, HarnessModel, route == Web);
        await using (var first = await Start(request => HarnessReply(request)))
        {
            using var opened = await first.PostAsync(route, GatewayTests.Request(route, HarnessModel, route == Web).ToJsonString(), Key("harnessrouter"));
            var wire = await GatewayTests.Success(opened);
            if (route == Responses)
            {
                var receipt = JsonNode.Parse(wire)!["output"]!.AsArray().Single(item => (string?)item?["name"] == Receipt);
                next["input"] = new JsonArray(receipt!.DeepClone(), JsonNode.Parse("""{"role":"user","content":"follow-up"}"""));
            }
            else if (route == Chat)
                next["messages"] = new JsonArray(JsonNode.Parse(wire)!["choices"]![0]!["message"]!.DeepClone(), JsonNode.Parse("""{"role":"user","content":"follow-up"}"""));
            else if (route == Messages)
                next["messages"] = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = JsonNode.Parse(wire)!["content"]!.DeepClone() },
                    JsonNode.Parse("""{"role":"user","content":"follow-up"}"""));
            else
            {
                var call = GatewayTests.StreamParts(wire).First(part => (string?)part["type"] == "tool-input-available" && (string?)part["toolName"] == Receipt);
                var id = (string)call["toolCallId"]!;
                next["messages"] = new JsonArray(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
                {
                    ["type"] = "dynamic-tool", ["toolName"] = Receipt, ["toolCallId"] = id, ["state"] = "output-available",
                    ["providerExecuted"] = true, ["input"] = call["input"]?.DeepClone(), ["output"] = GatewayTests.LastToolOutput(wire, id)["output"]!.DeepClone()
                }) }, JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"follow-up"}]}"""));
            }
        }

        await using var second = await Start(request => HarnessReply(request, "response-2"));
        using var continued = await second.PostAsync(route, next.ToJsonString(), Key("harnessrouter"));
        Assert.Contains("response-2", await GatewayTests.Success(continued));
        var sent = Assert.Single(second.Requests);
        Assert.Equal("response-1", (string?)sent.Body!["previous_response_id"]);
        Assert.Equal("session-1", (string?)sent.Body["metadata"]!["session_id"]);
        Assert.Equal("follow-up", (string?)sent.Body["input"]);
    }

    [Fact]
    public async Task Harness_rejects_mismatched_replay_and_reports_unfinished_streams()
    {
        await using var host = await Start(request => FixtureHost.Sse("""{"type":"response.output_text.delta","delta":"partial"}"""));
        using var conflict = await host.PostAsync(Responses, $$$$"""
            {"model":"{{{{HarnessModel}}}}","input":"test","harnessrouter":{"session_id":"a","response_id":"r","metadata":{"session_id":"b"}}}
            """, Key("harnessrouter"));
        Assert.False(conflict.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync(Responses, GatewayTests.Request(Responses, HarnessModel, true).ToJsonString(), Key("harnessrouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("partial", wire);
        Assert.Contains("response.failed", wire);
        Assert.DoesNotContain("response.completed", wire);
    }

    [Theory]
    [InlineData("llmstats")]
    [InlineData("osiris")]
    [InlineData("harnessrouter")]
    public async Task Unsupported_media_does_not_call_upstream(string provider)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync("/v1/images/generations", $$"""{"model":"{{provider}}/vendor/Model","prompt":"draw"}""", Key(provider));
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static JsonObject Options(string provider) => JsonNode.Parse($$$"""
        {"{{{provider}}}":{"future":{{{Future}}},"model":"wrong","stream":"wrong","authorization":"wrong"},"other":{"private":true}}
        """)!.AsObject();

    private static void CheckOptions(JsonNode body, string provider)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), body["future"]));
        Assert.Null(body[provider]);
        Assert.Null(body["other"]);
        Assert.Null(body["authorization"]);
    }

    private static HttpResponseMessage HarnessReply(FixtureHost.UpstreamRequest request, string id = "response-1")
    {
        var reply = $$"""
            {"id":"{{id}}","status":"completed","metadata":{"session_id":"session-1","api_key":"returned-credential","future":{{Future}}},"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11},"output":[{"type":"shell_command","id":"cmd-1","arguments":{"command":"echo hello"},"future":{{Future}}},{"type":"message","id":"msg-1","content":[{"type":"output_text","text":"hello"}]}]}
            """;
        return request.Stream ? FixtureHost.Sse(
            $$$$"""{"type":"response.created","response":{"id":"{{{{id}}}}","metadata":{"session_id":"session-1"}}}""",
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"shell_command","id":"cmd-1","status":"in_progress"}}""",
            """{"type":"response.output_text.delta","output_index":1,"content_index":0,"item_id":"msg-1","delta":"he"}""",
            $$"""{"type":"response.completed","response":{{reply}}}""") : FixtureHost.Json(reply);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddLLMStats().AddOsiris().AddHarnessRouter(),
            additionalHttpClients: ["llmstats", "osiris", "harnessrouter"]);
}
