using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class IndieRouterKeiInferenceTests
{
    private const string Indie = "indierouter", Kei = "keiinference";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string IndieModel = "deepseek-v4.1-flash", KeiModel = "combo/Video-XL";
    private static readonly (string, string) IndieKey = ("X-IndieRouter-Key", "indie-fixture");
    private static readonly (string, string) KeiKey = ("X-KeiInference-Key", "kei-fixture");

    [Fact]
    public async Task Discovery_uses_the_current_key_and_does_not_infer_modalities_or_cost_from_combo_names()
    {
        await using var host = await Start(r => (r.Host, r.Path, r.Headers["Authorization"]) switch
        {
            ("api.indierouter.ai", "/v1/models", "Bearer indie-fixture") => FixtureHost.Json($$"""
                {"data":[{"id":"{{IndieModel}}","kind":"chat","context_length":262144}]}
                """),
            ("kei.ai.id", "/v1/models", "Bearer kei-fixture") => FixtureHost.Json($$"""
                {"data":[{"id":"{{KeiModel}}","type":"Premium","pricing":{"input":"0","output":"0"} }]}
                """),
            ("kei.ai.id", "/v1/models", "Bearer second-tenant") => FixtureHost.Json("""{"data":[{"id":"Another-Combo"}]}"""),
            _ => throw new InvalidOperationException("Unexpected catalog request.")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(anonymous))!["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var first = await host.GetAsync("/v1/models", IndieKey, KeiKey);
        var models = JsonNode.Parse(await GatewayTests.Success(first))!["data"]!.AsArray();
        Assert.Equal(2, models.Count);
        var indie = Assert.Single(models, m => (string?)m?["id"] == $"{Indie}/{IndieModel}")!;
        var kei = Assert.Single(models, m => (string?)m?["id"] == $"{Kei}/{KeiModel}")!;
        Assert.Equal("language", (string?)indie["type"]);
        Assert.Equal(262144, (int?)indie["context_window"]);
        Assert.Equal(0.0000000032m, (decimal?)indie["pricing"]!["input_cache_read"]);
        Assert.Equal("language", (string?)kei["type"]);
        Assert.Null(kei["tags"]);
        Assert.Null(kei["pricing"]);

        using var second = await host.GetAsync("/v1/models", (KeiKey.Item1, "second-tenant"));
        var entitled = Assert.Single(JsonNode.Parse(await GatewayTests.Success(second))!["data"]!.AsArray());
        Assert.Equal("keiinference/Another-Combo", (string?)entitled!["id"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.False(r.Headers.ContainsKey(IndieKey.Item1));
            Assert.False(r.Headers.ContainsKey(KeiKey.Item1));
        });
    }

    [Theory]
    [InlineData(Indie, Chat, Chat, false)]
    [InlineData(Indie, Chat, Chat, true)]
    [InlineData(Indie, Responses, Responses, false)]
    [InlineData(Indie, Responses, Responses, true)]
    [InlineData(Indie, Messages, Messages, false)]
    [InlineData(Indie, Messages, Messages, true)]
    [InlineData(Indie, Vercel, Responses, true)]
    [InlineData(Kei, Chat, Chat, false)]
    [InlineData(Kei, Chat, Chat, true)]
    [InlineData(Kei, Responses, Chat, true)]
    [InlineData(Kei, Messages, Chat, false)]
    [InlineData(Kei, Vercel, Chat, true)]
    public async Task Native_and_compatibility_routes_preserve_options_and_use_the_correct_transport(string id, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var (key, domain, model) = Provider(id);
        var request = GatewayTests.Request(ingress, $"{id}/{model}", stream);
        var options = new JsonObject { [id] = JsonNode.Parse("""{"native_option":{"value":[false,7,null]},"model":"ignored"}""") };
        request[ingress == Vercel ? "providerMetadata" : ingress != upstream ? id : "providerOptions"] = ingress != Vercel && ingress != upstream
            ? options[id]!.DeepClone() : options;
        if (ingress == upstream) request["future_wire_field"] = "untouched";
        using var response = await host.PostAsync(ingress, request.ToJsonString(), key,
            ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(domain, sent.Host);
        Assert.Equal($"Bearer {key.Item2}", sent.Headers["Authorization"]);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal("[false,7,null]", sent.Body["native_option"]!["value"]!.ToJsonString());
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        if (ingress == upstream) Assert.Equal("untouched", (string?)sent.Body["future_wire_field"]);
        if (upstream == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
        if (id == Indie && upstream == Responses)
        {
            Assert.Null(sent.Body["previous_response_id"]);
            Assert.Null(sent.Body["include"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kei_forwards_tools_tool_results_and_stream_options_and_surfaces_upstream_errors(bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"error":{"code":"combo_tool_not_supported","message":"This combo rejected the requested tool."}}
            """, HttpStatusCode.BadRequest));
        var request = JsonNode.Parse("""
            {"model":"keiinference/combo/Video-XL","messages":[{"role":"user","content":"lookup"},
              {"role":"assistant","tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},
              {"role":"tool","tool_call_id":"call_1","content":"found"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],
             "tool_choice":{"type":"function","function":{"name":"lookup"}},"parallel_tool_calls":false}
            """)!.AsObject();
        request["stream"] = stream;
        if (stream) request["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var result = await host.PostAsync(Chat, request.ToJsonString(), KeiKey);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        var error = JsonNode.Parse(await result.Content.ReadAsStringAsync())!["error"]!;
        Assert.Equal("combo_tool_not_supported", (string?)error["code"]);
        Assert.Equal("This combo rejected the requested tool.", (string?)error["message"]);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        foreach (var name in new[] { "messages", "tools", "tool_choice", "parallel_tool_calls", "stream", "stream_options" })
            Assert.True(JsonNode.DeepEquals(request[name], sent.Body![name]), name);
    }

    [Theory]
    [InlineData(Indie)]
    [InlineData(Kei)]
    public async Task Vercel_replays_function_calls_and_results_as_inline_history(string id)
    {
        var (key, _, model) = Provider(id);
        var indie = id == Indie;
        await using var host = await Start(r =>
        {
            if ((r.Body?[indie ? "input" : "messages"] as JsonArray)?.Count > 1 || r.Method == "GET") return FixtureHost.Reply(r);
            if (!indie) return FixtureHost.Sse("""
                {"id":"cc_1","object":"chat.completion.chunk","created":1,"model":"combo/Video-XL","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"q\":"}}]}}]}
                """, """
                {"id":"cc_1","object":"chat.completion.chunk","created":1,"model":"combo/Video-XL","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"7}"}}]},"finish_reason":"tool_calls"}]}
                """, "[DONE]");
            const string item = """{"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":"{ \"q\": 7 }","status":"completed","future_item":{"keep":true}}""";
            return FixtureHost.Sse($$"""{"type":"response.output_item.done","sequence_number":1,"output_index":0,"item":{{item}} }""",
                $$"""{"type":"response.completed","sequence_number":2,"response":{"id":"resp_1","object":"response","model":"{{model}}","status":"completed","created_at":1,"output":[{{item}}]} }""");
        });
        var request = GatewayTests.Request(Vercel, $"{id}/{model}", true);
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","description":"Find a value","inputSchema":{"type":"object"}}]""");
        using var first = await host.PostAsync(Vercel, request.ToJsonString(), key);
        var wire = await GatewayTests.Success(first);
        var tool = GatewayTests.Part(wire, "tool-input-available");
        var approval = GatewayTests.Part(wire, "tool-approval-request");
        var result = new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = tool["toolCallId"]!.DeepClone(),
            ["toolName"] = tool["toolName"]!.DeepClone(), ["state"] = "output-available", ["input"] = tool["input"]!.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true,
                ["signature"] = approval["signature"]?.DeepClone() },
            ["output"] = "found", ["callProviderMetadata"] = tool["providerMetadata"]?.DeepClone() };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(result) });
        using var next = await host.PostAsync(Vercel, request.ToJsonString(), key);
        Assert.Contains("hello", await GatewayTests.Success(next));
        var sent = host.Requests.Last(r => r.Method == "POST").Body!;
        if (indie)
        {
            var input = sent["input"]!.AsArray();
            Assert.Equal("call_1", (string?)input[1]!["call_id"]);
            Assert.Equal("fc_1", (string?)input[1]!["id"]);
            Assert.True((bool?)input[1]!["future_item"]!["keep"]);
            Assert.Equal("{ \"q\": 7 }", (string?)input[1]!["arguments"]);
            Assert.Equal("call_1", (string?)input[2]!["call_id"]);
            Assert.Equal("found", (string?)input[2]!["output"]);
            Assert.Null(sent["previous_response_id"]);
        }
        else
        {
            var messages = sent["messages"]!.AsArray();
            Assert.Equal("call_1", (string?)messages[1]!["tool_calls"]![0]!["id"]);
            Assert.Equal("{\"q\":7}", (string?)messages[1]!["tool_calls"]![0]!["function"]!["arguments"]);
            Assert.Equal("call_1", (string?)messages[2]!["tool_call_id"]);
            Assert.Equal("found", (string?)messages[2]!["content"]);
        }
    }

    private static ((string, string) Key, string Domain, string Model) Provider(string id)
        => id == Indie ? (IndieKey, "api.indierouter.ai", IndieModel) : (KeiKey, "kei.ai.id", KeiModel);

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddIndieRouter().AddKeiInference(), additionalHttpClients: [Indie, Kei]);
}
