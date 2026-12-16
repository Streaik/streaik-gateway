using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Octen;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class OctenTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Model = "octen/anthropic/claude-sonnet-5.5";
    private static readonly (string, string) Key = ("X-Octen-Key", "octen-fixture-key");

    [Fact]
    public async Task Catalog_uses_documented_ids_and_requires_a_key()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Catalog is static."));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("octen/", await Success(anonymous));
        using var authorized = await host.GetAsync("/v1/models", Key);
        var models = (await Body(authorized))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)models[Model]!["type"]);
        Assert.Contains("agent", models["octen/research/pro-visual"]!["tags"]!.ToJsonString());
        Assert.Equal("embedding", (string?)models["octen/octen-vl-embedding-large"]!["type"]);
        Assert.Equal("image", (string?)models["octen/grounded/image"]!["type"]);
        Assert.Equal("video", (string?)models["octen/grounded/video"]!["type"]);
    }

    [Theory]
    [InlineData(Chat, false, Chat)]
    [InlineData(Chat, true, Chat)]
    [InlineData(Messages, false, Messages)]
    [InlineData(Messages, true, Messages)]
    [InlineData(Responses, false, Messages)]
    [InlineData(Web, true, Messages)]
    public async Task Chat_models_use_native_protocols_and_preserve_tool_options(string route, bool stream, string native)
    {
        await using var host = await Start(FixtureHost.Reply);
        var input = Request(route, Model, stream);
        var tool = JsonNode.Parse(native == Messages
            ? """{"type":"octen_search","name":"octen_search","parameters":{"max_searches":2}}"""
            : """{"type":"octen_search","parameters":{"max_searches":2}}""")!;
        var options = new JsonObject { ["tools"] = new JsonArray(tool) };
        if (route == Web)
        {
            options["top_k"] = 7;
            input["providerMetadata"] = new JsonObject { ["octen"] = options };
        }
        else input["octen"] = options;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key);
        Assert.Contains("hello", await Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.octen.ai", native, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal("Bearer " + Key.Item2, sent.Headers["Authorization"]);
        Assert.Equal("anthropic/claude-sonnet-5.5", (string?)sent.Body!["model"]);
        Assert.Equal(2, (int?)sent.Body["tools"]![0]!["parameters"]!["max_searches"]);
        if (native == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (route == Web)
        {
            Assert.True((int?)sent.Body["max_tokens"] > 0);
            Assert.Equal(7, (int?)sent.Body["top_k"]);
        }
    }

    [Fact]
    public async Task Native_chat_search_frames_and_thought_signatures_are_not_rewritten()
    {
        await using var host = await Start(_ => Sse(
            """{"type":"search_done","id":"c","object":"chat.completion.chunk","created":1,"model":"openai/gpt-5.4","search_results":[{"query":"otter","results":[{"url":"https://example.org"}]}]}""",
            """{"type":"content","id":"c","object":"chat.completion.chunk","created":1,"model":"openai/gpt-5.4","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"c_0","type":"function","function":{"name":"test","arguments":"{}"},"thought_signature":"upstream-signature"}]}}]}""",
            """{"type":"usage","id":"c","object":"chat.completion.chunk","created":1,"model":"openai/gpt-5.4","usage":{"prompt_tokens":4,"completion_tokens":3,"total_tokens":7,"num_search_queries":1}}"""));
        using var response = await host.PostAsync(Chat, """
            {"model":"octen/openai/gpt-5.4","messages":[{"role":"user","content":"test"}],"stream":true,"stream_options":{"include_usage":true}}
            """, Key);
        var body = await Success(response);
        Assert.Contains("search_results", body);
        Assert.Contains("upstream-signature", body);
        Assert.Contains("num_search_queries", body);
    }

    [Fact]
    public async Task Embeddings_preserve_batch_order_encoding_and_vl_contents()
    {
        await using var host = await Start(call => call.Path switch
        {
            "/embedding" => FixtureHost.Json("""{"code":0,"data":{"results":[{"index":1,"embedding":[2]},{"index":0,"embedding":[1]}]},"meta":{"usage":{"input_tokens":6}}}"""),
            "/vl-embedding" => FixtureHost.Json("""{"code":0,"data":{"results":[{"index":0,"embedding":[3]}]},"meta":{"usage":{"input_tokens":7},"warning":"truncated"}}"""),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var text = await host.PostAsync("/v1/embeddings", """
            {"model":"octen/octen-embedding-4b","input":["a","b"],"dimensions":1,"encoding_format":"base64","octen":{"input_type":"query"}}
            """, Key);
        var vectors = await Body(text);
        Assert.Equal("AACAPw==", (string?)vectors["data"]![0]!["embedding"]);
        Assert.Equal("AAAAQA==", (string?)vectors["data"]![1]!["embedding"]);
        Assert.Equal(6, (int?)vectors["usage"]!["prompt_tokens"]);
        using var vl = await host.PostAsync("/v1/embeddings", """
            {"model":"octen/octen-vl-embedding","input":{"contents":[{"text":"tree"},{"image":"https://example.org/tree.jpg"}]},"octen":{"enable_fusion":true}}
            """, Key);
        Assert.Equal(3, (int?)(await Body(vl))["data"]![0]!["embedding"]![0]);
        Assert.Equal(1, (int?)host.Requests.First().Body!["dimension"]);
        Assert.Equal("query", (string?)host.Requests.First().Body!["input_type"]);
        Assert.Equal("https://example.org/tree.jpg", (string?)host.Requests.Last().Body!["input"]!["contents"]![1]!["image"]);
    }

    [Fact]
    public async Task Images_use_one_native_route_for_generation_edits_and_previews()
    {
        await using var host = await Start(call => call.Stream ? Sse(
            """{"type":"image_generation.partial_image","id":"img","partial_image_index":0,"b64_json":"AQID"}""",
            """{"type":"image_generation.completed","id":"img","output_format":"png","b64_json":"BAUG"}""")
            : FixtureHost.Json("""{"id":"img","created":1,"output_format":"png","data":[{"b64_json":"BAUG"}]}"""));
        using var preview = await host.PostAsync("/v1/images/generations", """
            {"model":"octen/openai/gpt-image-2","prompt":"trees","stream":true,"partial_images":1}
            """, Key);
        Assert.Contains("image_generation.partial_image", await Success(preview));
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"octen/openai/gpt-image-2","prompt":"paint it green","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Key);
        Assert.Equal("BAUG", (string?)(await Body(edit))["data"]![0]!["b64_json"]);
        Assert.All(host.Requests, sent => Assert.Equal("/v1/images/generations", sent.Path));
        Assert.Equal("data:image/png;base64,AQID", (string?)host.Requests.Last().Body!["image"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Video_polling_uses_the_correct_native_route_and_downloads_without_credentials(bool grounded)
    {
        var path = grounded ? "/v1/grounded-generation" : "/v1/videos";
        var model = grounded ? "grounded/video" : "google/veo-3.1";
        var polls = 0;
        await using var host = await Start(call => call.Path switch
        {
            var value when value == path => FixtureHost.Json(grounded ? """{"generation_id":"mm-1","modality":"video","status":"queued"}"""
                : """{"id":"mm-1","model":"google/veo-3.1","status":"queued"}"""),
            var value when value == path + "/mm-1" && Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"modality":"video","status":"queued"}"""),
            var value when value == path + "/mm-1" => FixtureHost.Json(grounded
                ? """{"modality":"video","status":"succeeded","output_url":"https://asset.example/clip.mp4?sig=private"}"""
                : """{"model":"google/veo-3.1","status":"completed","video_url":"https://asset.example/clip.mp4?sig=private"}"""),
            "/clip.mp4?sig=private" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$"""{"model":"octen/{{model}}","prompt":"trees","duration":5,"aspectRatio":"16:9"}""", Key);
        var operation = (string)(await Body(start))["operation"]!;
        Assert.DoesNotContain("mm-1", operation);
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key);
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        Assert.Empty(host.Requests.Last().Headers);
        Assert.Equal("16:9", (string?)host.Requests.First().Body!["aspect_ratio"]);
        Assert.Equal(grounded ? "video" : null, (string?)host.Requests.First().Body!["modality"]);
    }

    [Fact]
    public async Task Grounded_image_keeps_the_native_result_and_inlines_the_file()
    {
        await using var host = await Start(call => call.Path switch
        {
            "/v1/grounded-generation" => FixtureHost.Json("""{"generation_id":"mm-image","modality":"image","status":"queued"}"""),
            "/v1/grounded-generation/mm-image" => FixtureHost.Json("""{"generation_id":"mm-image","modality":"image","status":"succeeded","output_url":"https://asset.example/tree.png?sig=private","references":[{"title":"Tree"}]}"""),
            "/tree.png?sig=private" => Binary("image/png"),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"octen/grounded/image","prompt":"tree","octen":{"model":"google/gemini-3-pro-image","aspect_ratio":"1:1"}}
            """, Key);
        var output = await Body(response);
        Assert.Equal("AQID", (string?)output["data"]![0]!["b64_json"]);
        Assert.Equal("Tree", (string?)output["providerMetadata"]!["octen"]!["references"]![0]!["title"]);
        Assert.DoesNotContain("sig=private", output.ToJsonString());
        Assert.Equal("google/gemini-3-pro-image", (string?)host.Requests.First().Body!["model"]);
        Assert.Empty(host.Requests.Last().Headers);
    }

    [Fact]
    public async Task Answer_uses_native_usage_and_maps_numbered_citations()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"choices":[{"message":{"content":"Trees.[^1]"}}],"references":[{"num":1,"url":"https://example.org/trees","title":"Trees"}],
             "meta":{"usage":{"prompt_tokens":6,"completion_tokens":4,"total_tokens":10}}}
            """));
        using var response = await host.PostAsync(Responses, """{"model":"octen/answer","input":"Tell me about trees"}""", Key);
        var answer = await Body(response);
        Assert.Equal("Trees.[^1]", (string?)answer["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal("https://example.org/trees", (string?)answer["output"]![0]!["content"]![0]!["annotations"]![0]!["url"]);
        Assert.Equal(10, (int?)answer["usage"]!["total_tokens"]);
        Assert.Equal("/answer", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Search_agent_followup_replays_the_task_receipt_without_resending_old_messages()
    {
        await using var host = await Start(_ => Sse("""{"type":"status","task_id":"agent-first","status":"running"}""",
            """{"type":"content","choices":[{"delta":{"content":"Trees"}}]}""", """{"type":"finish"}""",
            """{"type":"usage","meta":{"billed_tier":"low","cost":0.05}}"""));
        using var first = await host.PostAsync(Responses, """{"model":"octen/agent/low","input":"first question"}""", Key);
        var output = (await Body(first))["output"]!.AsArray();
        var replay = new JsonObject { ["model"] = "octen/agent/low", ["input"] = new JsonArray(
            JsonNode.Parse("""{"role":"user","content":"first question"}"""), output[0]!.DeepClone(),
            JsonNode.Parse("""{"role":"user","content":"follow up"}""")) };
        using var followup = await host.PostAsync(Responses, replay.ToJsonString(), Key);
        await Success(followup);
        var sent = host.Requests.Last().Body!;
        Assert.Equal("/v1/agent", host.Requests.Last().Path);
        Assert.Equal("agent-first", (string?)sent["previous_task_id"]);
        Assert.Equal("follow up", (string?)Assert.Single(sent["messages"]!.AsArray())!["content"]);
    }

    [Fact]
    public async Task Research_defaults_to_the_report_without_confirmation()
    {
        await using var host = await Start(_ => Report());
        using var response = await host.PostAsync(Responses, """{"model":"octen/research/pro","input":"Research Artemis"}""", Key);
        Assert.Contains("Report text", await Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/research", sent.Path);
        Assert.True((bool?)sent.Body!["skip_plan_confirm"]);
        Assert.Equal("pro", (string?)sent.Body["tier"]);
    }

    [Fact]
    public async Task Research_with_no_flat_choices_falls_back_to_the_direct_report()
    {
        await using var host = await Start(call => (bool?)call.Body!["skip_plan_confirm"] == true ? Report()
            : Sse("""{"type":"plan","plan_id":"plan-1","plan":{"requires_selection":true,"interpretations":[]}}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"octen/research/lite","input":"Research Artemis","octen":{"skip_plan_confirm":false}}
            """, Key);
        Assert.Contains("Report text", await Success(response));
        Assert.Equal(new[] { false, true }, host.Requests.Select(call => (bool)call.Body!["skip_plan_confirm"]!));
    }

    [Fact]
    public async Task Search_agent_task_receipt_roundtrips_through_web_chat()
    {
        await using var host = await Start(_ => Sse("""{"type":"status","task_id":"agent-web","status":"running"}""",
            """{"type":"content","choices":[{"delta":{"content":"Trees"}}]}""", """{"type":"finish"}"""));
        var input = Request(Web, "octen/agent/low", true);
        using var first = await host.PostAsync(Web, input.ToJsonString(), Key);
        var wire = await Success(first);
        var call = Part(wire, "tool-input-available");
        var result = Part(wire, "tool-output-available");
        var receipt = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = call["toolName"]!.DeepClone(), ["state"] = "output-available",
            ["providerExecuted"] = true, ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["input"] = call["input"]!.DeepClone(),
            ["output"] = result["output"]!.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone() };
        input["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(receipt) });
        input["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"user_2","role":"user","parts":[{"type":"text","text":"follow up"}]}"""));
        using var continued = await host.PostAsync(Web, input.ToJsonString(), Key);
        Assert.Contains("Trees", await Success(continued));
        Assert.Equal("agent-web", (string?)host.Requests.Last().Body!["previous_task_id"]);
        Assert.Equal("follow up", (string?)Assert.Single(host.Requests.Last().Body!["messages"]!.AsArray())!["content"]);
    }

    [Fact]
    public async Task Research_choices_roundtrip_through_the_existing_web_input_tool()
    {
        await using var host = await Start(call => call.Body!["plan_id"] is null ? Sse("""
            {"type":"plan","plan_id":"plan-1","plan":{"requires_selection":true,"interpretations":[
             {"term":"Artemis","chosen":"moon","meanings":[{"id":"moon","label":"NASA program"},{"id":"myth","label":"Greek goddess"}]}]}}
            """) : Report());
        var input = Request(Web, "octen/research/standard", true);
        input["providerMetadata"] = JsonNode.Parse("""{"octen":{"skip_plan_confirm":false,"extra_context":"Compare interpretations"}}""");
        using var initial = await host.PostAsync(Web, input.ToJsonString(), Key);
        var wire = await Success(initial);
        var call = Part(wire, "tool-input-available");
        var approval = Part(wire, "tool-approval-request");
        Assert.Equal("ai_input_required", (string?)call["toolName"]);
        var form = call["input"]!;
        Assert.Equal("Artemis", (string?)form["requestedSchema"]!["properties"]!["choice_0"]!["title"]);
        var tool = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "ai_input_required", ["state"] = "output-available",
            ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["input"] = form.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true },
            ["output"] = JsonNode.Parse("""{"action":"accept","content":{"choice_0":"myth"}}""") };
        input["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(tool) });
        using var resumed = await host.PostAsync(Web, input.ToJsonString(), Key);
        Assert.Contains("Report text", await Success(resumed));
        Assert.Equal(2, host.Requests.Count);
        var sent = host.Requests.Last().Body!;
        Assert.Equal("plan-1", (string?)sent["plan_id"]);
        Assert.Equal("Artemis", (string?)sent["selections"]![0]!["term"]);
        Assert.Equal("myth", (string?)sent["selections"]![0]!["chosen"]);
        Assert.Equal("hello", (string?)sent["messages"]![0]!["content"]);
        Assert.Equal("Compare interpretations", (string?)sent["extra_context"]);
        Assert.Null(sent["skip_plan_confirm"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddOcten().AddStreaikReferences(), additionalHttpClients: ["octen", "octen-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await Success(response))!;
    private static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(frames.Select(frame => "data: " + JsonNode.Parse(frame)!.ToJsonString() + "\n\n")) + "data: [DONE]\n\n",
            Encoding.UTF8, "text/event-stream")
    };
    private static HttpResponseMessage Report() => Sse("""{"type":"content","choices":[{"delta":{"content":"Report text"}}]}""",
        """{"type":"finish","choices":[{"finish_reason":"stop"}]}""");
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
