using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public class QuiverAITests
{
    private static readonly (string, string) Key = ("x-quiverai-key", "fixture-quiver-key");
    private const string Model = "quiverai/arrow";
    private const string Catalog = """
        {"data":[
          {"id":"arrow","name":"Arrow","context_length":131072,"max_output_length":65536,
           "supported_operations":["open_responses","svg_generate","svg_vectorize","svg_edit","svg_animate","icon_generate","icon_edit","future_op"],
           "supported_sampling_parameters":[],"billing":{"kind":"token_usage","currency":"USD","unit":"millicents_per_million_tokens",
             "rates":{"input":400000,"output":2000000,"cached_input":40000,"cache_write":500000}}},
          {"id":"legacy","supported_operations":["svg_generate"],"pricing_credits":{"svg_generate":3},"pricing":{"svg_generate":"0.99"}},
          {"id":"unimplemented","supported_operations":["unknown"]}]}
        """;
    private const string Turn = """
        {"object":"response","id":"resp_quiver","created_at":1720000000,"model":"arrow","store":false,"status":"completed",
         "usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11,"input_tokens_details":{"cached_tokens":2,"cache_write_tokens":3}},
         "output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"I can draw that."}]},
                   {"id":"fc_1","type":"function_call","call_id":"call_1","name":"choose_color","status":"completed","arguments":"{}",
                    "native_style_provenance":{"source":"inline"}},
                   {"id":"ct_1","type":"custom_tool_call","call_id":"call_2","name":"write_svg","status":"completed","input":"<svg/>"}],
         "vendor_field":{"trace":"fixture"}}
        """;
    private const string Svg = "<svg xmlns='http://www.w3.org/2000/svg'><path d='M0 0'/></svg>";

    [Fact]
    public async Task DiscoveryIsCredentialScopedAndUsesTheExistingModelSchema()
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var first = await host.GetAsync("/v1/models", Key);
        var models = (await Body(first))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)models[Model]!["type"]);
        Assert.Equal(131072, (int?)models[Model]!["context_window"]);
        Assert.Equal(65536, (int?)models[Model]!["max_tokens"]);
        Assert.Equal(4m, (decimal?)models[Model]!["pricing"]!["input"]);
        Assert.Equal(20m, (decimal?)models[Model]!["pricing"]!["output"]);
        Assert.Equal(0.4m, (decimal?)models[Model]!["pricing"]!["input_cache_read"]);
        Assert.Equal(5m, (decimal?)models[Model]!["pricing"]!["input_cache_write"]);
        Assert.Null(models["quiverai/legacy"]!["pricing"]);
        Assert.DoesNotContain("quiverai/unimplemented", models.Keys);
        Assert.DoesNotContain("quiverai/future_op/arrow", models.Keys);
        Assert.All(models.Values, model => Assert.False(model!.AsObject().ContainsKey("providerMetadata")));
        foreach (var op in new[] { "svg_generate", "svg_vectorize", "svg_edit", "svg_animate", "icon_generate", "icon_edit" })
            Assert.Equal("image", (string?)models[$"quiverai/{op}/arrow"]!["type"]);
        using var other = await host.GetAsync("/v1/models", (Key.Item1, "different-key"));
        Assert.Empty((await Body(other))["data"]!.AsArray());
    }

    [Fact]
    public async Task NativeResponsesReplaysOrderedItemsOnAFreshGateway()
    {
        var request = JsonNode.Parse("""
            {"model":"quiverai/arrow","input":"Draw a triangle","temperature":1,"top_p":1,"presence_penalty":0,"include":[],
             "tools":[{"type":"function","name":"choose_color","parameters":{"type":"object"}},
                      {"type":"custom","name":"write_svg","format":{"type":"text"}}]}
            """)!.AsObject();
        JsonArray history = [JsonNode.Parse("""{"role":"user","content":"Draw a triangle"}""")];
        await using (var first = await Start(upstream =>
        {
            Assert.Equal("Draw a triangle", (string?)upstream.Body!["input"]);
            Assert.Equal("custom", (string?)upstream.Body["tools"]![1]!["type"]);
            Assert.Null(upstream.Body["temperature"]);
            Assert.Null(upstream.Body["top_p"]);
            Assert.Null(upstream.Body["presence_penalty"]);
            return FixtureHost.Json(Turn);
        }))
        {
            using var result = await first.PostAsync("/v1/responses", request.ToJsonString(), Key);
            var wire = await Body(result);
            Assert.Equal(Model, (string?)wire["model"]);
            Assert.Equal("fixture", (string?)wire["vendor_field"]!["trace"]);
            Assert.Equal(3, (int?)wire["usage"]!["input_tokens_details"]!["cache_write_tokens"]);
            foreach (var item in wire["output"]!.AsArray()) history.Add(item!.DeepClone());
        }
        history.Add(JsonNode.Parse("""{"type":"function_call_output","call_id":"call_1","output":"blue"}"""));
        history.Add(JsonNode.Parse("""{"type":"custom_tool_call_output","call_id":"call_2","output":"saved"}"""));
        await using var second = await Start(upstream =>
        {
            var sent = upstream.Body!["input"]!.AsArray();
            Assert.Equal(new[] { "message", "message", "function_call", "custom_tool_call", "function_call_output", "custom_tool_call_output" },
                sent.Select(item => (string?)item!["type"] ?? "message"));
            Assert.Equal("fc_1", (string?)sent[2]!["id"]);
            Assert.Equal("inline", (string?)sent[2]!["native_style_provenance"]!["source"]);
            Assert.Equal("<svg/>", (string?)sent[3]!["input"]);
            Assert.Equal("saved", (string?)sent[5]!["output"]);
            return FixtureHost.Json(Turn);
        });
        request["input"] = history;
        using var replay = await second.PostAsync("/v1/responses", request.ToJsonString(), Key);
        Assert.Equal(Model, (string?)(await Body(replay))["model"]);
    }

    [Theory]
    [InlineData("\"store\":true")]
    [InlineData("\"previous_response_id\":\"resp_quiver\"")]
    [InlineData("\"background\":true")]
    [InlineData("\"include\":[\"reasoning.encrypted_content\"]")]
    [InlineData("\"allow_styles\":true")]
    public async Task RejectsStatefulOrUnsupportedControls(string control)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/responses", $$"""{"model":"{{Model}}","input":"draw",{{control}}}""", Key);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
    }

    [Fact]
    public async Task StreamsNativeResponsesAndTranslatesApiChatViaExistingAdapter()
    {
        var result = JsonNode.Parse(Turn)!;
        result["output"]!.AsArray().RemoveAt(2);
        var frame = new JsonObject { ["type"] = "response.completed", ["sequence_number"] = 3, ["response"] = result };
        await using var host = await Start(upstream =>
        {
            Assert.True((bool?)upstream.Body!["stream"]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"event: response.completed\ndata: {frame.ToJsonString()}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        using var native = await host.PostAsync("/v1/responses", $$"""{"model":"{{Model}}","input":"draw","stream":true}""", Key);
        var stream = await GatewayTests.Success(native);
        Assert.Contains("event: response.completed", stream);
        Assert.Contains("native_style_provenance", stream);
        Assert.True(stream.IndexOf("msg_1", StringComparison.Ordinal) < stream.IndexOf("fc_1", StringComparison.Ordinal));
        using var chat = await host.PostAsync("/api/chat", $$$"""
            {"model":"{{{Model}}}","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"draw"}]}],
             "tools":[{"name":"choose_color","inputSchema":{"type":"object"}}]}
            """, Key);
        var chatStream = await GatewayTests.Success(chat);
        Assert.Contains("I can draw that.", chatStream);
        Assert.Contains("choose_color", chatStream);
        Assert.Contains("tool-input-available", chatStream);
        var tool = GatewayTests.Part(chatStream, "tool-input-available");
        var metadata = tool["providerMetadata"]!;
        Assert.Equal("fc_1", (string?)metadata["quiverai"]!["nativeItem"]!["id"]);
        var approval = GatewayTests.Part(chatStream, "tool-approval-request");
        var decision = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true, ["signature"] = approval["signature"]?.DeepClone() };

        await using var fresh = await Start(upstream =>
        {
            var input = upstream.Body!["input"]!.AsArray();
            Assert.Equal("fc_1", (string?)input.Single(item => (string?)item!["type"] == "function_call")!["id"]);
            Assert.Equal("blue", (string?)input.Single(item => (string?)item!["type"] == "function_call_output")!["output"]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"event: response.completed\ndata: {frame.ToJsonString()}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        using var followup = await fresh.PostAsync("/api/chat", $$$"""
            {"model":"{{{Model}}}","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"draw"}]},
                {"id":"m2","role":"assistant","parts":[{"type":"dynamic-tool","toolCallId":"call_1","toolName":"choose_color",
                 "state":"output-available","input":{},"output":"blue","callProviderMetadata":{{{metadata.ToJsonString()}}},"approval":{{{decision.ToJsonString()}}}}]}],
             "tools":[{"name":"choose_color","inputSchema":{"type":"object"}}]}
            """, Key);
        Assert.Contains("tool-input-available", await GatewayTests.Success(followup));
    }

    [Theory]
    [InlineData("/v1/images/edits", "svg_edit", "/v1/svgs/edits", "\"prompt\":\"rounder\",\"quiverai\":{\"svg\":\"<svg/>\",\"max_review_steps\":2}")]
    [InlineData("/api/images", "svg_animate", "/v1/svgs/animations", "\"providerOptions\":{\"quiverai\":{\"svg_source\":{\"url\":\"https://example.com/input.svg\"},\"temperature\":0.6}}")]
    [InlineData("/v1/images/edits", "svg_vectorize", "/v1/svgs/vectorizations", "\"images\":[{\"image_url\":\"https://example.com/image.png\"}],\"quiverai\":{\"temperature\":null,\"top_p\":1,\"presence_penalty\":0}")]
    [InlineData("/v1/images/generations", "icon_generate", "/v1/icons/generations", "\"quiverai\":{\"subjects\":[{\"text\":\"Inbox\"}],\"style\":{\"prompt\":\"round\"}}")]
    [InlineData("/v1/images/edits", "icon_edit", "/v1/icons/edits", "\"quiverai\":{\"svg_source\":{\"base64\":\"PHN2Zy8+\"},\"stroke\":{\"color\":\"#abc\"}}")]
    public async Task RoutesDeterministicMediaOperations(string route, string operation, string expected, string fields)
    {
        await using var host = await Start(upstream =>
        {
            Assert.Equal(expected, upstream.Path);
            Assert.Equal("arrow", (string?)upstream.Body!["model"]);
            switch (operation)
            {
                case "svg_edit": Assert.Equal(2, (int?)upstream.Body["max_review_steps"]); break;
                case "svg_animate": Assert.Equal(0.6, (double?)upstream.Body["temperature"]); break;
                case "svg_vectorize":
                    foreach (var key in new[] { "temperature", "top_p", "presence_penalty" }) Assert.False(upstream.Body.AsObject().ContainsKey(key));
                    break;
                case "icon_generate": Assert.Equal("Inbox", (string?)upstream.Body["subjects"]![0]!["text"]); break;
                case "icon_edit": Assert.Equal("#abc", (string?)upstream.Body["stroke"]!["color"]); break;
            }
            return FixtureHost.Json(operation == "icon_edit" ? $$"""{"svg":"{{Svg}}","changed":true,"credits":2}"""
                : $$"""{"data":[{"svg":"{{Svg}}"}],"credits":2}""");
        });
        using var response = await host.PostAsync(route, $$"""{"model":"quiverai/{{operation}}/arrow",{{fields}}}""", Key);
        var wire = await Body(response);
        Assert.Equal(2, (int?)wire["providerMetadata"]!["quiverai"]!["credits"]);
        if (route == "/api/images") Assert.StartsWith("data:image/svg+xml;base64,", (string?)wire["images"]![0]);
        else Assert.Equal("svg", (string?)wire["output_format"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.quiver.ai", request.Host);
            var authorization = request.Headers.GetValueOrDefault("Authorization");
            if (request.Path == "/v1/models")
                return FixtureHost.Json(authorization == $"Bearer {Key.Item2}" ? Catalog : """{"data":[]}""");
            Assert.Equal($"Bearer {Key.Item2}", authorization);
            if (request.Path == "/v1/responses")
            {
                Assert.Equal("arrow", (string?)request.Body!["model"]);
                Assert.False((bool?)request.Body["store"]);
                Assert.False((bool?)request.Body["allow_styles"]);
                Assert.Null(request.Body["include"]);
                Assert.Null(request.Body["previous_response_id"]);
            }
            return reply(request);
        }, docketRouterQuiverVerbatik: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
