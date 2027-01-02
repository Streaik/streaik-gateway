using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class GoogleInteractionsTests
{
    private const string PricedModel = "google/gemini-3.8-flash";
    private const string Usage = """
        {"total_input_tokens":100,"total_cached_tokens":20,"total_output_tokens":30,"total_thought_tokens":10,"total_tokens":140}
        """;
    // 80 regular input, 20 cached input, 40 output (including thoughts), at the catalog's per-token rates.
    private const decimal Cost = 0.000423m;
    private const string Answer = """
        {"id":"private-google-run","status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"From Gemini"}]}],"usage":{"total_input_tokens":7,"total_output_tokens":3,"total_tokens":10}}
        """;
    private const string Banana = "google/gemini-nano-banana-3";
    private const string ImageBlock = """{"type":"image","mime_type":"image/png","data":"AQID"}""";

    [Theory]
    [InlineData("/api/chat", true, "source-url")]
    [InlineData("/v1/chat/completions", true, "annotations")]
    [InlineData("/v1/chat/completions", false, "annotations")]
    [InlineData("/v1/responses", true, "response.output_text.annotation.added")]
    [InlineData("/v1/responses", false, "url_citation")]
    [InlineData("/v1/messages", true, "citations_delta")]
    [InlineData("/v1/messages", false, "web_search_result_location")]
    public async Task Interaction_citations_survive_projection(string route, bool stream, string marker)
    {
        const string annotations = """[{"type":"url_citation","url":"https://example.test/a","title":"Evidence","start_index":4,"end_index":8},{"type":"place_citation","url":"https://example.test/b","name":"Museum"},{"type":"file_citation","document_uri":"gs://bucket/file"}]""";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream);
            return stream ? FixtureHost.Sse(
                """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"🌍news"}}""",
                $$$"""{"event_type":"step.delta","index":0,"delta":{"type":"text_annotation_delta","annotations":{{{annotations}}}}}""",
                Completed("""{"status":"completed"}"""))
                : FixtureHost.Json($$$"""{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"🌍news","annotations":{{{annotations}}}}]}]}""");
        }, liveProviders: true);
        var model = route == "/v1/chat/completions" ? Banana : PricedModel;
        using var response = await host.PostAsync(route, GatewayTests.Request(route, model, stream).ToJsonString(), ("x-google-key", "gemini-test"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(marker, wire);
        Assert.Contains("Museum", wire);
        Assert.Contains("Evidence", wire);
        if (route == "/v1/chat/completions")
        {
            var message = stream ? Frames(wire).Select(frame => frame["choices"]?[0]?["delta"]).First(delta => delta?["annotations"] is not null)
                : JsonNode.Parse(wire)!["choices"]![0]!["message"];
            var links = message!["annotations"]!.AsArray();
            Assert.Equal(2, links.Count);
            Assert.Equal(1, (int?)links[0]!["url_citation"]!["start_index"]);
            Assert.Equal(4, (int?)links[0]!["google"]!["start_index"]);
        }
        if (route == "/api/chat")
        {
            var source = GatewayTests.Part(wire, "source-url");
            Assert.Equal("https://example.test/a", (string?)source["url"]);
            Assert.Equal(4, (int?)source["providerMetadata"]?["google"]?["raw"]?["start_index"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_round_trips_a_signature_on_its_original_thought_step(bool stream)
    {
        const string thought = """{"type":"thought","signature":"opaque+google/signature=="}""";
        const string call = """{"type":"function_call","id":"fn_date","name":"get_current_date_time","arguments":{}}""";
        const string secondCall = """{"type":"function_call","id":"fn_zone","name":"lookup_zone","arguments":{"zone":"Europe/Amsterdam"}}""";
        const string output = """{"type":"model_output","content":[{"type":"text","text":"Let me check."}]}""";
        var responseRound = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream);
            Assert.False((bool?)request.Body!["store"]);
            Assert.Null(request.Body["previous_interaction_id"]);
            if (++responseRound == 1)
            {
                return stream ? FixtureHost.Sse(
                    """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                    """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"opaque+google/signature=="}}""",
                    """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"Let me check."}}""",
                    $$"""{"event_type":"step.start","index":2,"step":{{call}}}""",
                    $$"""{"event_type":"step.start","index":3,"step":{{secondCall}}}""",
                    Completed("""{"status":"requires_action"}"""))
                    : FixtureHost.Json($$"""{"status":"requires_action","steps":[{{thought}},{{output}},{{call}},{{secondCall}}]}""");
            }

            var steps = request.Body["input"]!.AsArray();
            Assert.Equal(new[] { "user_input", "thought", "model_output", "function_call", "function_call", "function_result", "function_result" },
                steps.Select(step => (string?)step!["type"]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(thought), steps[1]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(output), steps[2]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(call), steps[3]));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(secondCall), steps[4]));
            Assert.Equal("fn_zone", (string?)steps[5]!["call_id"]);
            Assert.Equal("lookup_zone", (string?)steps[5]!["name"]);
            Assert.Equal("fn_date", (string?)steps[6]!["call_id"]);
            Assert.Equal("get_current_date_time", (string?)steps[6]!["name"]);
            return stream ? FixtureHost.Sse(Completed(Answer)) : FixtureHost.Json(Answer);
        }, liveProviders: true);

        const string route = "/v1/responses";
        var body = GatewayTests.Request(route, PricedModel, stream);
        body["tools"] = JsonNode.Parse("""
            [{"type":"function","name":"get_current_date_time","parameters":{"type":"object"}},
             {"type":"function","name":"lookup_zone","parameters":{"type":"object"}}]
            """);
        using var first = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        var wire = await GatewayTests.Success(first);
        var response = stream ? Frames(wire).Single(frame => (string?)frame["type"] == "response.completed")["response"]! : JsonNode.Parse(wire)!;
        var items = response["output"]!.AsArray();
        Assert.Equal(new[] { "message", "function_call", "function_call", "reasoning" }, items.Select(item => (string?)item!["type"]));
        var replay = (string)items[3]!["encrypted_content"]!;
        Assert.Equal("opaque+google/signature==", (string?)JsonNode.Parse(replay[(replay.IndexOf(':') + 1)..])!["steps"]![0]!["signature"]);
        if (stream)
            Assert.True(JsonNode.DeepEquals(items[3], Assert.Single(Frames(wire), frame => (string?)frame["type"] == "response.output_item.done"
                && (string?)frame["item"]?["type"] == "reasoning")["item"]));

        body["input"] = new JsonArray(JsonNode.Parse("""{"type":"message","role":"user","content":"hello"}"""));
        var history = body["input"]!.AsArray();
        foreach (var item in items) history.Add(item!.DeepClone());
        foreach (var item in items.Where(item => (string?)item!["type"] == "function_call").Reverse())
            history.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = item!["call_id"]!.DeepClone(), ["output"] = "Done" });
        using var second = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(second));
        Assert.Equal(2, responseRound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Api_chat_streams_and_replays_hosted_Google_tools_without_dispatching_them(bool fromResponsesHistory)
    {
        const string call = """{"type":"google_search_call","id":"search_1","arguments":{"queries":["Delft weather"]},"signature":"search-call"}""";
        const string result = """{"type":"google_search_result","call_id":"search_1","result":[{"search_suggestions":"suggestion"}],"signature":"search-result"}""";
        const string urlCall = """{"type":"url_context_call","id":"url_1","arguments":{"urls":["https://example.test/"]},"signature":"url-call"}""";
        const string urlResult = """{"type":"url_context_result","call_id":"url_1","result":[{"url":"https://example.test/","status":"error"}],"is_error":true,"signature":"url-result"}""";
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            Assert.False((bool?)request.Body!["store"]);
            if (++rounds == 1)
            {
                return FixtureHost.Sse(
                    $$"""{"event_type":"step.start","index":0,"step":{{call}}}""",
                    """{"event_type":"step.stop","index":0}""",
                    """{"event_type":"step.start","index":1,"step":{"type":"google_search_result","call_id":"search_1"}}""",
                    """{"event_type":"step.delta","index":1,"delta":{"type":"google_search_result","result":[{"search_suggestions":"suggestion"}],"signature":"search-result"}}""",
                    $$"""{"event_type":"step.start","index":2,"step":{{urlCall}}}""",
                    $$"""{"event_type":"step.start","index":3,"step":{{urlResult}}}""",
                    """{"event_type":"step.delta","index":4,"delta":{"type":"text","text":"Found it."}}""",
                    Completed($$"""{"status":"completed","steps":[{{call}},{{result}},{{urlCall}},{{urlResult}}]}"""));
            }
            var steps = request.Body["input"]!.AsArray();
            Assert.Equal(7, steps.Count);
            foreach (var (expected, index) in new[] { call, result, urlCall, urlResult }.Select((step, i) => (step, i + 1)))
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), steps[index]), steps.ToJsonString());
            Assert.Equal("Found it.", (string?)steps[5]!["content"]![0]!["text"]);
            return FixtureHost.Sse(Completed(Answer));
        }, liveProviders: true);
        const string route = "/api/chat";
        var body = GatewayTests.Request(route, PricedModel, true);
        body["providerMetadata"] = JsonNode.Parse("""{"google":{"tools":[{"type":"google_search"},{"type":"url_context"}]}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        var frames = Frames(await GatewayTests.Success(response));
        var calls = frames.Where(frame => (string?)frame["type"] == "tool-input-available").ToArray();
        Assert.Equal(new[] { "google_search", "url_context" }, calls.Select(frame => (string?)frame["toolName"]));
        Assert.All(calls, frame => Assert.True((bool?)frame["providerExecuted"]));
        var searchResult = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available");
        var urlError = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-error");
        Assert.True((bool?)searchResult["providerExecuted"]);
        Assert.True((bool?)urlError["providerExecuted"]);
        Assert.True(System.Array.IndexOf(frames, searchResult) < System.Array.FindIndex(frames, frame => (string?)frame["type"] == "text-delta"));
        Assert.DoesNotContain(frames, frame => (string?)frame["type"] == "tool-approval-request");
        var saved = SavedGoogleParts(frames);
        if (fromResponsesHistory)
        {
            var reasoning = Assert.Single(saved, part => (string?)part?["type"] == "reasoning")!;
            var snapshot = reasoning["providerMetadata"]!["google"]!["googleInteractionsReplay"]!.ToJsonString();
            reasoning["providerMetadata"] = new JsonObject { ["openai"] = new JsonObject
                { ["reasoningEncryptedContent"] = "streaik-google-replay-v1:" + snapshot } };
        }
        saved.Add(new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = calls[1]["toolCallId"]!.DeepClone(),
            ["toolName"] = "url_context", ["input"] = calls[1]["input"]!.DeepClone(), ["providerExecuted"] = true,
            ["state"] = "output-error", ["errorText"] = urlError["errorText"]!.DeepClone(), ["toolMetadata"] = calls[1]["toolMetadata"]!.DeepClone() });
        body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "hosted", ["parts"] = saved });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","id":"follow-up","parts":[{"type":"text","text":"Thanks!"}]}"""));
        using var next = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(next));
        Assert.Equal(2, rounds);
    }

    [Theory]
    [InlineData("delta")]
    [InlineData("sparse")]
    [InlineData("later-step")]
    [InlineData("terminal")]
    [InlineData("legacy")]
    public async Task Api_chat_replays_saved_Google_images_as_ordered_model_output(string mode)
    {
        const string thought = """{"type":"thought","signature":"image-turn-signature"}""";
        const string secondImage = """{"type":"image","mime_type":"image/jpeg","data":"BAUG"}""";
        const string annotation = """[{"type":"url_citation","url":"https://example.test/trees"}]""";
        var image = JsonNode.Parse(ImageBlock)!;
        image["annotations"] = JsonNode.Parse(annotation);
        var output = mode == "legacy" ? $$"""{"type":"model_output","content":[{{ImageBlock}}]}"""
            : $$"""{"type":"model_output","content":[{{image.ToJsonString()}}, {"type":"text","text":"Here you go."}, {{secondImage}}]}""";
        const string later = """{"type":"model_output","content":[{"type":"text","text":"Caption."}]}""";
        var upstreamCalls = 0;
        var body = GatewayTests.Request("/api/chat", Banana, true);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            Assert.False((bool?)request.Body!["store"]);
            Assert.False(request.Body.AsObject().ContainsKey("previous_interaction_id"));
            if (++upstreamCalls == 1)
            {
                if (mode is "terminal" or "legacy") return FixtureHost.Sse(Completed($$"""{"status":"completed","steps":[{{thought}},{{output}}]}"""));
                var stream = new List<string> {
                    """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                    """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"image-turn-signature"}}""",
                    """{"event_type":"step.stop","index":0}""",
                    """{"event_type":"step.start","index":1,"step":{"type":"model_output"}}""",
                    $$"""{"event_type":"step.delta","index":1,"delta":{{ImageBlock}}}""",
                    $$$"""{"event_type":"step.delta","index":1,"delta":{"type":"image_annotation_delta","annotations":{{{annotation}}}}}""",
                    """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"Here you "}}""",
                    """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"go."}}""",
                    $$"""{"event_type":"step.delta","index":1,"delta":{{secondImage}}}""",
                    """{"event_type":"step.stop","index":1}""" };
                if (mode == "later-step") stream.AddRange([
                    """{"event_type":"step.start","index":2,"step":{"type":"model_output"}}""",
                    """{"event_type":"step.delta","index":2,"delta":{"type":"text","text":"Caption."}}""",
                    """{"event_type":"step.stop","index":2}""",
                ]);
                stream.Add(Completed(mode switch
                {
                    "delta" => """{"status":"completed"}""",
                    "later-step" => $$"""{"status":"completed","steps":[{{later}}]}""",
                    _ => $$"""{"status":"completed","steps":[{"type":"model_output","content":[{{ImageBlock}}]}]}"""
                }));
                return FixtureHost.Sse(stream.ToArray());
            }
            return FixtureHost.Sse(Completed(Answer));
        }, liveProviders: true);

        using var first = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var frames = Frames(await GatewayTests.Success(first));
        var parts = SavedGoogleParts(frames, includeReplay: mode != "legacy");
        Assert.Equal(mode == "legacy" ? 1 : 2, parts.Count(part => (string?)part?["type"] == "dynamic-tool"));
        Assert.DoesNotContain(frames, frame => (string?)frame["type"] is "file" or "tool-approval-request");
        if (mode != "legacy")
        {
            var replay = Assert.Single(parts, part => (string?)part?["type"] == "reasoning")!.ToJsonString();
            Assert.DoesNotContain("AQID", replay);
            Assert.DoesNotContain("BAUG", replay);
        }
        body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "banana-1", ["parts"] = parts });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","id":"next-turn","parts":[{"type":"text","text":"Thanks!"}]}"""));
        using var second = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(second));
        var input = host.Requests.Last().Body!["input"]!.AsArray();
        Assert.Equal("user_input", (string?)input[0]!["type"]);
        Assert.EndsWith("Thanks!", (string?)input[^1]!["content"]!.AsArray()[^1]!["text"]);
        if (mode == "legacy") Assert.All(input, step => Assert.Equal("user_input", (string?)step!["type"]));
        else
        {
            Assert.Equal(mode == "later-step" ? 5 : 4, input.Count);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(thought), input[1]), input.ToJsonString());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(output), input[2]), input.ToJsonString());
            if (mode == "later-step") Assert.True(JsonNode.DeepEquals(JsonNode.Parse(later), input[3]), input.ToJsonString());
        }
        if (mode == "terminal")
        {
            parts[2]!["output"]!["content"]![0]!["data"] = "CCCC";
            using var changed = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);
            Assert.Contains("does not match the saved interaction", await changed.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, upstreamCalls);
    }

    private static JsonArray SavedGoogleParts(JsonNode[] frames, bool includeReplay = true)
    {
        var parts = new JsonArray(JsonNode.Parse("""{"type":"step-start"}"""));
        var text = string.Concat(frames.Where(frame => (string?)frame["type"] == "text-delta").Select(frame => (string?)frame["delta"]));
        if (text.Length != 0) parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var frame in frames.Where(frame => (string?)frame["type"] == "tool-output-available"))
        {
            var call = Assert.Single(frames, candidate => (string?)candidate["type"] == "tool-input-available"
                && JsonNode.DeepEquals(candidate["toolCallId"], frame["toolCallId"]));
            parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available",
                ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["toolName"] = call["toolName"]!.DeepClone(),
                ["providerExecuted"] = true, ["toolMetadata"] = call["toolMetadata"]?.DeepClone(), ["input"] = call["input"]!.DeepClone(),
                ["output"] = frame["output"]!.DeepClone(), ["resultProviderMetadata"] = frame["providerMetadata"]?.DeepClone() });
        }
        if (includeReplay)
            foreach (var reasoning in frames.Where(frame => (string?)frame["type"] == "reasoning-end" && frame["providerMetadata"] is not null))
                parts.Add(new JsonObject { ["type"] = "reasoning", ["text"] = "", ["state"] = "done", ["providerMetadata"] = reasoning["providerMetadata"]!.DeepClone() });
        return parts;
    }

    [Theory]
    [InlineData("delta")]
    [InlineData("terminal")]
    [InlineData("both")]
    public async Task Api_chat_keeps_mixed_formats_native_and_emits_playable_inline_files(string mode)
    {
        var formats = JsonNode.Parse("""
            [{"type":"text","mime_type":"text/plain"},{"type":"image","mime_type":"image/png","image_size":"2K"},
             {"type":"audio","mime_type":"audio/l16","sample_rate":16000,"delivery":"inline"},
             {"type":"video","duration":"6s","aspect_ratio":"9:16","resolution":"1080p","delivery":"inline"}]
            """)!;
        const string audio = """{"type":"audio","mime_type":"audio/l16","sample_rate":16000,"channels":1,"data":"AQIDBA=="}""";
        const string video = """{"type":"video","mime_type":"video/mp4","data":"BQYHCA=="}""";
        var body = GatewayTests.Request("/api/chat", PricedModel, true);
        body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["response_format"] = formats } };
        var expectedOutput = JsonNode.Parse($$"""{"type":"model_output","content":[{"type":"text","text":"Mixed reply"},{{ImageBlock}},{{audio}},{{video}}]}""")!;
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            Assert.True(JsonNode.DeepEquals(formats, request.Body!["response_format"]));
            Assert.False(request.Body!.AsObject().ContainsKey("service_tier"));
            if (++rounds > 1)
            {
                var steps = request.Body["input"]!.AsArray();
                Assert.Equal(new[] { "user_input", "thought", "model_output", "user_input" }, steps.Select(step => (string?)step!["type"]));
                Assert.True(JsonNode.DeepEquals(expectedOutput, steps[2]), steps.ToJsonString());
                return FixtureHost.Sse(Completed(Answer));
            }
            var events = new List<string> {
                """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"fixture"}}""",
                """{"event_type":"step.start","index":1,"step":{"type":"model_output"}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"Mixed reply"}}""",
            };
            if (mode != "terminal") events.AddRange([
                $$"""{"event_type":"step.delta","index":1,"delta":{{ImageBlock}}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"audio","mime_type":"audio/l16","sample_rate":16000,"channels":1,"data":"AQI="}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"video","mime_type":"video/mp4","data":"BQY="}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"audio","data":"AwQ="}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"video","data":"Bwg="}}""",
            ]);
            var terminal = mode == "delta" ? """{"status":"completed"}""" : $$"""
                {"status":"completed","steps":[{"type":"thought","signature":"fixture"},{"type":"model_output","content":[
                    {"type":"text","text":"Mixed reply"},{{ImageBlock}},{{audio}},{{video}}]}]}
                """;
            events.Add(Completed(JsonNode.Parse(terminal)!.ToJsonString()));
            return FixtureHost.Sse(events.ToArray());
        }, liveProviders: true);

        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var stream = await GatewayTests.Success(response);
        var frames = Frames(stream);
        Assert.Single(frames, frame => (string?)frame["delta"] == "Mixed reply");
        Assert.DoesNotContain(frames, frame => (string?)frame["type"] == "file");
        var files = frames.Select(frame => frame["output"]?["content"]?[0]?["resource"]).OfType<JsonNode>().ToArray();
        Assert.Equal(2, files.Length);
        Assert.Contains(frames, frame => (string?)frame["output"]?["content"]?[0]?["mimeType"] == "image/png"
            && (string?)frame["output"]?["content"]?[0]?["data"] == "AQID");
        Assert.Contains(files, file => (string?)file["mimeType"] == "video/mp4" && (string?)file["blob"] == "BQYHCA==");
        var wav = (string)Assert.Single(files, file => (string?)file["mimeType"] == "audio/wav")["blob"]!;
        var wave = Convert.FromBase64String(wav);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wave, 0, 4));
        Assert.Equal(16000, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(24)));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, wave[44..]);
        var snapshot = Assert.Single(frames, frame => (string?)frame["type"] == "reasoning-end")["providerMetadata"]!.ToJsonString();
        Assert.DoesNotContain(wav, snapshot);
        Assert.DoesNotContain("BQYHCA==", snapshot);
        body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "mixed", ["parts"] = SavedGoogleParts(frames) });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","id":"follow-up","parts":[{"type":"text","text":"Thanks!"}]}"""));
        using var followUp = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(followUp));
        Assert.Equal(2, rounds);
    }

    [Fact]
    public async Task Api_chat_Google_speech_preserves_single_entry_array_and_returns_browser_MIME()
    {
        const string model = "google/gemini-3.8-flash-tts";
        var formats = JsonNode.Parse("""[{"type":"audio","mime_type":"audio/mp3","delivery":"inline","sample_rate":24000,"bit_rate":64000}]""")!;
        var body = GatewayTests.Request("/api/chat", model, true);
        body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["response_format"] = formats } };
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/interactions", request.Path);
            Assert.True(JsonNode.DeepEquals(formats, request.Body!["response_format"]));
            return FixtureHost.Json("""
                {"status":"completed","steps":[{"type":"model_output","content":[{"type":"audio","mime_type":"audio/mp3","data":"AQID"}]}]}
                """);
        }, liveProviders: true);
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var file = Assert.Single(Frames(await GatewayTests.Success(response)), frame => (string?)frame["type"] == "file");
        Assert.Equal("data:audio/mpeg;base64,AQID", (string?)file["url"]);
    }

    [Fact]
    public async Task Api_chat_Omni_video_only_preserves_format_and_returns_polled_video()
    {
        const string model = "google/gemini-omni-1.2-flash";
        var format = JsonNode.Parse("""{"type":"video","aspect_ratio":"9:16","duration":"6s","delivery":"inline","resolution":"1080p"}""")!;
        var body = GatewayTests.Request("/api/chat", model, true);
        body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["response_format"] = format, ["service_tier"] = "priority" } };
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v1beta/interactions/omni-chat") return FixtureHost.Json("""
                {"status":"completed","model":"gemini-omni-1.2-flash","steps":[{"type":"model_output",
                 "content":[{"type":"video","mime_type":"video/mp4","data":"AQID"}]}]}
                """);
            Assert.Equal("/v1beta/interactions", request.Path);
            Assert.True(JsonNode.DeepEquals(format, request.Body!["response_format"]));
            Assert.True((bool?)request.Body["background"]);
            Assert.Equal("priority", (string?)request.Body["service_tier"]);
            return FixtureHost.Json("""{"id":"omni-chat","status":"in_progress"}""");
        }, configure: services => services.AddStreaikReferences(), liveProviders: true);
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var output = Assert.Single(Frames(await GatewayTests.Success(response)), frame => (string?)frame["output"]?["structuredContent"]?["status"] == "completed");
        Assert.Equal("AQID", (string?)output["output"]!["content"]![0]!["resource"]!["blob"]);
        Assert.Equal("video/mp4", (string?)output["output"]!["content"]![0]!["resource"]!["mimeType"]);
    }

    [Theory]
    [InlineData("delta", null)]
    [InlineData("terminal", null)]
    [InlineData("both", null)]
    [InlineData("terminal", "object")]
    [InlineData("terminal", "mixed")]
    public async Task Nano_Banana_image_only_chat_is_a_single_completed_provider_activity(string mode, string? configuration)
    {
        const string image = """{"type":"image","mime_type":"image/png","image_size":"2K","aspect_ratio":"16:9","background":"opaque"}""";
        var expectedFormat = JsonNode.Parse(configuration switch
        {
            "object" => image,
            "mixed" => $$"""[{"type":"text"},{{image}},{"type":"audio","delivery":"inline"},{"type":"video","delivery":"inline"}]""",
            _ => """[{"type":"text"},{"type":"image"}]"""
        })!;
        var body = GatewayTests.Request("/api/chat", Banana, true);
        if (configuration is not null)
        {
            var clientFormat = expectedFormat.DeepClone();
            var clientImage = configuration == "object" ? clientFormat : clientFormat[1]!;
            clientImage["delivery"] = "inline";
            body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["response_format"] = clientFormat } };
        }
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            Assert.True(JsonNode.DeepEquals(expectedFormat, request.Body!["response_format"]));
            var frames = new List<string>
            {
                """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"fixture"}}""",
                """{"event_type":"step.stop","index":0}""",
                """{"event_type":"step.start","index":1,"step":{"type":"model_output"}}"""
            };
            if (mode != "terminal") frames.Add($$"""{"event_type":"step.delta","index":1,"delta":{{ImageBlock}}}""");
            frames.Add("""{"event_type":"step.stop","index":1}""");
            frames.Add(Completed(mode == "delta" ? """{"id":"banana","status":"completed"}"""
                : $$"""{"id":"banana","status":"completed","steps":[{"type":"model_output","content":[{{ImageBlock}}]}]}"""));
            return FixtureHost.Sse(frames.ToArray());
        }, liveProviders: true);

        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var events = Frames(await GatewayTests.Success(response));
        var call = Assert.Single(events, node => (string?)node["type"] == "tool-input-available");
        var output = Assert.Single(events, node => (string?)node["type"] == "tool-output-available");
        Assert.Equal("image_generation", (string?)call["toolName"]);
        Assert.Equal((string?)call["toolCallId"], (string?)output["toolCallId"]);
        Assert.True((bool?)call["providerExecuted"]);
        Assert.True((bool?)output["providerExecuted"]);
        var embedded = Assert.Single(output["output"]!["content"]!.AsArray())!;
        Assert.Equal("image", (string?)embedded["type"]);
        Assert.Equal("image/png", (string?)embedded["mimeType"]);
        Assert.Equal("AQID", (string?)embedded["data"]);
        Assert.DoesNotContain(events, node => (string?)node["type"] is "tool-approval-request" or "file");
        Assert.Single(events, node => (string?)node["type"] == "reasoning-end");
        Assert.Equal("stop", (string?)Assert.Single(events, node => (string?)node["type"] == "finish")["finishReason"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nano_Banana_chat_completions_keeps_text_and_images_on_the_Interactions_route(bool stream)
    {
        var answer = $$"""{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Done."},{{ImageBlock}}]}]}""";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream);
            Assert.Equal(false, (bool?)request.Body!["store"]);
            return stream ? FixtureHost.Sse(Completed(answer)) : FixtureHost.Json(answer);
        }, liveProviders: true);
        var body = await Post(host, "/v1/chat/completions", Banana, stream);
        var messages = (stream ? Frames(body) : [JsonNode.Parse(body)!]).Select(frame => frame["choices"]![0]![stream ? "delta" : "message"]).ToArray();
        Assert.Contains(messages, message => (string?)message?["content"] == "Done.");
        var imageMessage = Assert.Single(messages, message => message?["images"] is not null)!;
        var image = Assert.Single(imageMessage["images"]!.AsArray())!;
        Assert.Equal("data:image/png;base64,AQID", (string?)image["image_url"]!["url"]);
        Assert.DoesNotContain(messages, message => message?["tool_calls"] is not null);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Nano_Banana_responses_keeps_text_and_projects_native_image_item(bool stream, bool imageTool)
    {
        var request = GatewayTests.Request("/v1/responses", Banana, stream);
        if (imageTool)
            request["tools"] = JsonNode.Parse("""[{"type":"image_generation","size":"1024x1024","output_format":"png"}]""");
        var answer = $$"""
            {"id":"banana","status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Here you go."},{{ImageBlock}}]}],
             "usage":{"total_input_tokens":7,"total_output_tokens":3,"total_tokens":10} }
            """;
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            AssertInteraction(upstream, stream);
            Assert.Null(upstream.Body!["tools"]);
            var formats = upstream.Body["response_format"]!.AsArray();
            Assert.Equal(new[] { "text", "image" }, formats.Select(format => (string?)format!["type"]));
            Assert.False(formats[1]!.AsObject().ContainsKey("delivery"));
            Assert.Equal(imageTool ? "image/png" : null, (string?)formats[1]!["mime_type"]);
            Assert.Equal(imageTool ? "1K" : null, (string?)formats[1]!["image_size"]);
            return stream ? FixtureHost.Sse(
                """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"Here you go."}}""",
                $$"""{"event_type":"step.delta","index":0,"delta":{{ImageBlock}}}""",
                """{"event_type":"step.stop","index":0}""", Completed(JsonNode.Parse(answer)!.ToJsonString())) : FixtureHost.Json(answer);
        }, liveProviders: true);
        using var response = await host.PostAsync("/v1/responses", request.ToJsonString(), ("x-google-key", "gemini-test"));
        var body = await GatewayTests.Success(response);
        var frames = stream ? Frames(body) : [];
        Assert.True(!stream || frames.Any(node => (string?)node["type"] == "response.completed"), body);
        var result = stream ? Assert.Single(frames, node => (string?)node["type"] == "response.completed")["response"]! : JsonNode.Parse(body)!;
        Assert.Equal("Here you go.", (string?)result["output"]![0]!["content"]![0]!["text"]);
        var image = result["output"]![1]!;
        Assert.Equal("image_generation_call", (string?)image["type"]);
        Assert.Equal("completed", (string?)image["status"]);
        Assert.Equal("AQID", (string?)image["result"]);
        Assert.Equal("png", (string?)image["output_format"]);
        Assert.Equal(10, (int?)result["usage"]!["total_tokens"]);
        if (stream)
        {
            var added = Assert.Single(frames, node => (string?)node["type"] == "response.output_item.added" && (int?)node["output_index"] == 1);
            var completed = Assert.Single(frames, node => (string?)node["type"] == "response.image_generation_call.completed");
            var done = Assert.Single(frames, node => (string?)node["type"] == "response.output_item.done" && (int?)node["output_index"] == 1);
            Assert.Equal((string?)image["id"], (string?)added["item"]!["id"]);
            Assert.Equal((string?)image["id"], (string?)completed["item_id"]);
            Assert.True(JsonNode.DeepEquals(image, done["item"]));
        }
    }

    [Theory]
    [InlineData("/v1/images/generations", false)]
    [InlineData("/v1/images/edits", true)]
    [InlineData("/api/images", false)]
    [InlineData("/api/images", true)]
    public async Task Nano_Banana_uses_image_only_interactions_on_image_endpoints(string route, bool edit)
    {
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            Assert.Equal("/v1beta/interactions", upstream.Path);
            Assert.Equal("gemini-nano-banana-3", (string?)upstream.Body!["model"]);
            Assert.Equal("image", (string?)upstream.Body["response_format"]!["type"]);
            if (edit) Assert.Equal("AQID", (string?)upstream.Body["input"]![1]!["data"]);
            return FixtureHost.Json($$"""{"status":"completed","steps":[{"type":"model_output","content":[{{ImageBlock}}]}]}""");
        }, liveProviders: true);
        var request = new JsonObject { ["model"] = Banana, ["prompt"] = "Draw a house and tree" };
        if (edit) request[route == "/api/images" ? "files" : "images"] = JsonNode.Parse(route == "/api/images"
            ? """[{"type":"file","mediaType":"image/png","data":"AQID"}]"""
            : """[{"image_url":"data:image/png;base64,AQID"}]""");
        using var response = await host.PostAsync(route, request.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("AQID", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Nano_Banana_catalog_exposes_chat_and_image_rows_under_one_model_id()
    {
        await using var host = await FixtureHost.StartAsync(upstream => upstream.Path switch
        {
            "/v1beta/models?pageSize=1000" => FixtureHost.Json("""
                {"models":[{"name":"models/gemini-nano-banana-3","displayName":"Nano Banana 3","inputTokenLimit":131072},
                           {"name":"models/nano-banana-pro-preview"},{"name":"models/gemini-3.1-flash-image"},
                           {"name":"models/imagen-4.0-generate-001"}]}
                """),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("{}"),
            _ => throw new InvalidOperationException(upstream.Path)
        }, liveProviders: true);
        using var response = await host.GetAsync("/v1/models", ("x-google-key", "gemini-test"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var id in new[] { Banana, "google/nano-banana-pro-preview", "google/gemini-3.1-flash-image" })
            Assert.Equal(new[] { "language", "image" }, models.Where(x => (string?)x!["id"] == id).Select(x => (string?)x!["type"]));
        Assert.Equal("image", (string?)Assert.Single(models, x => (string?)x!["id"] == "google/imagen-4.0-generate-001")!["type"]);
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/messages", false)]
    public async Task Gemini_usage_and_estimated_cost_survive_gateway_translation(string route, bool stream)
    {
        var answer = AnswerWithUsage(Usage);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream);
            return stream ? FixtureHost.Sse("""
                {"event_type":"step.delta","index":0,"delta":{"type":"text","text":"From Gemini"},"metadata":{"total_usage":{"total_input_tokens":100,"total_output_tokens":1}}}
                """, Completed(answer)) : FixtureHost.Json(answer);
        }, liveProviders: true);

        var body = await Post(host, route, PricedModel, stream);
        if (route == "/api/chat")
        {
            var metadata = FinishMetadata(body);
            AssertVercelUsage(metadata);
            AssertEstimate(metadata["providerMetadata"]?["gateway"]);
        }
        else if (route == "/v1/responses")
        {
            var result = stream ? Assert.Single(Frames(body), node => (string?)node["type"] == "response.completed")["response"]! : JsonNode.Parse(body)!;
            var usage = result["usage"]!;
            Assert.Equal(100, (int?)usage["input_tokens"]);
            Assert.Equal(40, (int?)usage["output_tokens"]);
            Assert.Equal(140, (int?)usage["total_tokens"]);
            Assert.Equal(20, (int?)usage["input_tokens_details"]?["cached_tokens"]);
            Assert.Equal(10, (int?)usage["output_tokens_details"]?["reasoning_tokens"]);
            AssertEstimate(result["metadata"]?["gateway"]);
        }
        else
        {
            var frames = stream ? Frames(body) : [JsonNode.Parse(body)!];
            var usage = (stream ? Assert.Single(frames, node => (string?)node["type"] == "message_delta") : frames[0])["usage"]!;
            Assert.Equal(80, (int?)usage["input_tokens"]);
            Assert.Equal(40, (int?)usage["output_tokens"]);
            Assert.Equal(20, (int?)usage["cache_read_input_tokens"]);
            Assert.Equal(10, (int?)usage["output_tokens_details"]?["thinking_tokens"]);
            AssertEstimate((stream ? Assert.Single(frames, node => (string?)node["type"] == "message_stop") : frames[0])["metadata"]?["gateway"]);
        }
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Api_chat_forwards_only_selected_native_Google_options_and_keeps_client_tools()
    {
        var metadata = JsonNode.Parse("""
            {"generation_config":{"thinking_level":"low","thinking_summaries":"none","seed":0,"future_config":{"flag":false}},
             "tools":[{"type":"google_search","search_types":["web_search"]},{"type":"google_maps","enable_widget":false,"latitude":0,"longitude":4.8},
                      {"type":"url_context"},{"type":"code_execution"}],
             "response_format":[{"type":"text","mime_type":"application/json","schema":{"type":"object"}}],
             "service_tier":"standard","future_option":{"items":[0,false,null,{"keep_exact_case":"yes"}]},
             "MODEL":"ignored","agent":"ignored","stream":false,"store":true,"background":true,"input":"ignored",
             "previous_interaction_id":"ignored","webhook_config":{},"api_key":"ignored","headers":{"x-test":"ignored"}}
            """)!;
        var body = GatewayTests.Request("/api/chat", PricedModel, true);
        body["maxOutputTokens"] = 128;
        body["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"}}]""");
        body["providerMetadata"] = new JsonObject { ["google"] = metadata, ["openai"] = new JsonObject { ["unrelated"] = true } };

        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            return FixtureHost.Sse(Completed(Answer));
        }, liveProviders: true);
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(response));

        var sent = Assert.Single(host.Requests).Body!.AsObject();
        Assert.Equal("gemini-3.8-flash", (string?)sent["model"]);
        Assert.True((bool?)sent["stream"]);
        Assert.False((bool?)sent["store"]);
        Assert.Equal("user_input", (string?)sent["input"]![0]!["type"]);
        foreach (var key in new[] { "response_format", "service_tier", "future_option" })
            Assert.True(JsonNode.DeepEquals(metadata[key], sent[key]), key);
        var generation = metadata["generation_config"]!.DeepClone();
        generation["max_output_tokens"] = 128;
        Assert.True(JsonNode.DeepEquals(generation, sent["generation_config"]));
        var tools = sent["tools"]!.AsArray();
        Assert.Equal("function", (string?)tools[0]!["type"]);
        Assert.Equal("lookup", (string?)tools[0]!["name"]);
        Assert.Equal(metadata["tools"]!.AsArray().Count + 1, tools.Count);
        Assert.All(tools.Skip(1).Select((tool, i) => (tool, i)), entry =>
            Assert.True(JsonNode.DeepEquals(metadata["tools"]![entry.i], entry.tool)));
        foreach (var key in new[] { "MODEL", "agent", "background", "previous_interaction_id", "webhook_config", "api_key", "headers", "unrelated", "providerMetadata" })
            Assert.False(sent.ContainsKey(key), key);
    }

    [Theory]
    [InlineData("function")]
    [InlineData("mcp_server")]
    public async Task Api_chat_does_not_accept_client_or_Mcp_tools_in_Google_metadata(string type)
    {
        var body = GatewayTests.Request("/api/chat", PricedModel, true);
        body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject
            { ["tools"] = new JsonArray(new JsonObject { ["type"] = type, ["name"] = "lookup" }) } };
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(Completed(Answer)), liveProviders: true);
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("Google chat metadata must contain only provider-native tools.", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Api_chat_uses_latest_cumulative_usage_even_without_a_step_index_or_reported_total()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            return FixtureHost.Sse("""
                {"event_type":"step.delta","index":0,"delta":{"type":"text","text":"From Gemini"},"metadata":{"total_usage":{"total_input_tokens":100,"total_output_tokens":1}}}
                """, """
                {"event_type":"interaction.completed","interaction":{"id":"private-google-run","status":"completed","usage":{}},"metadata":{"total_usage":{"total_input_tokens":100,"total_cached_tokens":20,"total_output_tokens":30,"total_thought_tokens":10}}}
                """);
        }, liveProviders: true);
        var metadata = FinishMetadata(await Post(host, "/api/chat", PricedModel, stream: true));
        AssertVercelUsage(metadata);
        AssertEstimate(metadata["providerMetadata"]?["gateway"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"total_input_tokens":100}""")]
    public async Task Api_chat_leaves_missing_usage_and_cost_unknown(string? usage)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            return FixtureHost.Sse(Completed(AnswerWithUsage(usage)));
        }, liveProviders: true);
        var metadata = FinishMetadata(await Post(host, "/api/chat", PricedModel, stream: true));
        Assert.Null(metadata["usage"]?["promptTokens"]);
        Assert.Null(metadata["usage"]?["completionTokens"]);
        Assert.Null(metadata["usage"]?["totalTokens"]);
        Assert.Null(metadata["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Api_chat_reports_usage_without_cost_for_an_unpriced_model()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            return FixtureHost.Json(AnswerWithUsage(Usage));
        }, liveProviders: true);
        var metadata = FinishMetadata(await Post(host, "/api/chat", "google/gemini-fixture-unpriced", stream: true));
        AssertVercelUsage(metadata);
        Assert.Null(metadata["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Google_chat_completions_preserves_native_routing_and_stream_usage_opt_in(bool stream, bool includeUsage)
    {
        const string usage = """
            {"prompt_tokens":100,"completion_tokens":40,"total_tokens":140,"prompt_tokens_details":{"cached_tokens":20},"completion_tokens_details":{"reasoning_tokens":10}}
            """;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("generativelanguage.googleapis.com", request.Host);
            Assert.Equal("/v1beta/openai/chat/completions", request.Path);
            Assert.Equal("gemini-3.8-flash", (string?)request.Body?["model"]);
            Assert.Equal(stream, request.Stream);
            Assert.Equal(includeUsage, (bool?)request.Body?["stream_options"]?["include_usage"] ?? false);
            if (!stream) return FixtureHost.Json("""
                {"id":"chat_1","model":"gemini-3.8-flash","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"From Gemini"},"finish_reason":"stop"}],"usage":
                """ + usage + "}");
            const string finish = """
                {"id":"chat_1","model":"gemini-3.8-flash","created":1,"choices":[{"index":0,"delta":{"content":"From Gemini"},"finish_reason":"stop"}]}
                """;
            return includeUsage ? FixtureHost.Sse(finish, """
                {"id":"chat_1","model":"gemini-3.8-flash","created":1,"choices":[],"usage":
                """ + usage + "}", "[DONE]") : FixtureHost.Sse(finish, "[DONE]");
        }, liveProviders: true);

        var body = await Post(host, "/v1/chat/completions", PricedModel, stream, includeUsage);
        var frames = stream ? Frames(body) : [JsonNode.Parse(body)!];
        if (!stream || includeUsage)
        {
            var result = Assert.Single(frames, node => node["usage"] is not null);
            Assert.Equal(140, (int?)result["usage"]?["total_tokens"]);
            AssertEstimate(result["metadata"]?["gateway"]);
        }
        else
        {
            Assert.All(frames, node =>
            {
                Assert.Null(node["usage"]);
                Assert.Null(node["metadata"]?["gateway"]?["cost"]);
            });
        }
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"google/gemini-3-flash","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"Hello"}]}]}""", "text-delta")]
    [InlineData("/v1/responses", """{"model":"google/gemini-3-flash","input":"Hello","stream":true}""", "response.output_text.delta")]
    [InlineData("/v1/messages", """{"model":"google/gemini-3-flash","max_tokens":32,"messages":[{"role":"user","content":"Hello"}],"stream":true}""", "content_block_delta")]
    public async Task Existing_streaming_contracts_use_Google_Interactions_internally(string route, string body, string fragment)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            Assert.Equal("gemini-3-flash", (string?)request.Body!["model"]);
            Assert.False((bool)request.Body["store"]!);
            Assert.Equal("user_input", (string?)request.Body["input"]![0]!["type"]);
            Assert.Equal("Hello", (string?)request.Body["input"]![0]!["content"]![0]!["text"]);
            if (route == "/v1/messages") Assert.Equal(32, (int?)request.Body["generation_config"]!["max_output_tokens"]);
            return FixtureHost.Sse("""{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"From Gemini"}}""",
                "{\"event_type\":\"interaction.completed\",\"interaction\":" + Answer + "}");
        }, liveProviders: true);
        using var response = await host.PostAsync(route, body, ("x-google-key", "gemini-test"), ("x-openai-key", "unrelated"));
        var output = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(fragment, output);
        Assert.Contains("From Gemini", output);
        Assert.DoesNotContain("The upstream stream ended unexpectedly", output);
        Assert.DoesNotContain("private-google-run", output);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/responses", """{"model":"google/gemini-3-flash","input":"Hello"}""")]
    [InlineData("/v1/messages", """{"model":"google/gemini-3-flash","max_tokens":32,"messages":[{"role":"user","content":"Hello"}]}""")]
    public async Task Existing_json_contracts_use_Google_Interactions_internally(string route, string body)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: false);
            return FixtureHost.Json(Answer);
        }, liveProviders: true);
        using var response = await host.PostAsync(route, body, ("x-google-key", "gemini-test"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("From Gemini", output);
        Assert.Contains("google/gemini-3-flash", output);
        Assert.DoesNotContain("private-google-run", output);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Agent_catalog_and_Vercel_execution_do_not_expose_native_resource_routes()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("gemini-test", request.Headers["x-goog-api-key"]);
            return (request.Method, request.Path) switch
            {
                ("GET", "/v1beta/models?pageSize=1000") => FixtureHost.Json("""{"models":[{"name":"models/gemini-3-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/veo-3.1-generate-preview"},{"name":"models/gemini-embedding-2"}]}"""),
                ("GET", "/v1beta/agents?page_size=1000") => FixtureHost.Json("""{"data":[{"id":"trip-planner","display_name":"Trip Planner"}],"next_page_token":"more"}"""),
                ("GET", "/v1beta/agents?page_size=1000&page_token=more") => FixtureHost.Json("""{"agents":[{"id":"trip-planner"},{"id":"second"}]}"""),
                ("POST", "/v1beta/interactions") => StartAgent(request),
                ("DELETE", "/v1beta/interactions/private-google-run") => new(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException("Unexpected Google request.")
            };
        }, liveProviders: true);

        using var catalog = await host.GetAsync("/v1/models", ("x-google-key", "gemini-test"));
        var data = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        var agent = Assert.Single(data, x => (string?)x?["id"] == "google/agents/trip-planner")!;
        Assert.Equal("language", (string?)agent["type"]);
        Assert.Equal("agent", (string?)Assert.Single(agent["tags"]!.AsArray()));
        Assert.Contains(data, x => (string?)x?["type"] == "video");
        Assert.Contains(data, x => (string?)x?["type"] == "embedding");
        Assert.Contains(data, x => (string?)x?["type"] == "transcription");

        using var chat = await host.PostAsync("/api/chat",
            """{"model":"google/agents/trip-planner","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"Plan a visit"}]}]}""",
            ("x-google-key", "gemini-test"));
        var output = await GatewayTests.Success(chat);
        Assert.Contains("From Gemini", output);
        Assert.DoesNotContain("private-google-run", output);
        Assert.Single(host.Requests, x => x.Method == "DELETE");
        var upstreamCount = host.Requests.Count;
        using var list = await host.GetAsync("/v1beta/agents", ("x-google-key", "gemini-test"));
        using var lookup = await host.GetAsync("/v1beta/agents/trip-planner", ("x-google-key", "gemini-test"));
        using var create = await host.PostAsync("/v1beta/interactions", "{}", ("x-google-key", "gemini-test"));
        Assert.All(new[] { list, lookup, create }, result => Assert.Equal(HttpStatusCode.NotFound, result.StatusCode));
        Assert.Equal(upstreamCount, host.Requests.Count);

        static HttpResponseMessage StartAgent(FixtureHost.UpstreamRequest request)
        {
            AssertInteraction(request, stream: true);
            Assert.Equal("trip-planner", (string?)request.Body!["agent"]);
            Assert.Null(request.Body["model"]);
            Assert.True((bool)request.Body["store"]!);
            return FixtureHost.Sse("{\"event_type\":\"interaction.completed\",\"interaction\":" + Answer + "}");
        }
    }

    [Fact]
    public async Task Function_calls_with_signatures_round_trip_through_existing_chat_fields()
    {
        const string nativeTool = """
            {"id":"private-google-run","status":"requires_action","steps":[{"type":"function_call","id":"fn_1","name":"lookup","arguments":{"city":"Delft"},"signature":"google-signature"}]}
            """;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: false);
            var steps = request.Body!["input"]!.AsArray();
            if (steps.Count == 1)
            {
                Assert.Equal("lookup", (string?)request.Body["tools"]![0]!["name"]);
                return FixtureHost.Json(nativeTool);
            }
            Assert.Equal("google-signature", (string?)steps[1]!["signature"]);
            Assert.Equal("fn_1", (string?)steps[1]!["id"]);
            Assert.Equal("fn_1", (string?)steps[2]!["call_id"]);
            Assert.Equal("lookup", (string?)steps[2]!["name"]);
            return FixtureHost.Json(Answer);
        }, liveProviders: true);
        var request = JsonNode.Parse("""
            {"model":"google/gemini-3-flash","max_tokens":128,"messages":[{"role":"user","content":"Find Delft"}],
             "tools":[{"name":"lookup","input_schema":{"type":"object","properties":{"city":{"type":"string"}}}}]}
            """)!;
        using var first = await host.PostAsync("/v1/messages", request.ToJsonString(), ("x-google-key", "gemini-test"));
        var message = JsonNode.Parse(await GatewayTests.Success(first))!;
        Assert.Equal("tool_use", (string?)message["stop_reason"]);
        var next = request["messages"]!.AsArray();
        next.Add(new JsonObject { ["role"] = "assistant", ["content"] = message["content"]!.DeepClone() });
        next.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject
            { ["type"] = "tool_result", ["tool_use_id"] = (string?)message["content"]![0]!["id"], ["content"] = "Found" }) });
        using var second = await host.PostAsync("/v1/messages", request.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(second));
    }

    [Fact]
    public async Task Api_chat_replays_Gemini_tool_rounds_in_order_with_stateless_native_steps()
    {
        static JsonNode[] Steps(string json) => JsonNode.Parse(json)!.AsArray().Select(node => node!).ToArray();

        var expected = new List<JsonNode>(Steps("""[{"type":"user_input","content":[{"type":"text","text":"hello"}]}]"""));
        var firstRound = Steps("""
            [{"type":"thought","signature":"thought-one","summary":[{"type":"text","text":"Checking history."}]},
             {"type":"model_output","content":[{"type":"text","text":"Let me look."}]},
             {"type":"function_call","id":"fn_a","name":"lookup","arguments":{"city":"Delft"},"signature":"signature-a"},
             {"type":"function_call","id":"fn_b","name":"lookup","arguments":{"city":"Leiden"},"signature":"signature-b"}]
            """);
        var secondRound = Steps("""
            [{"type":"thought","signature":"thought-two"},
             {"type":"function_call","id":"fn_c","name":"lookup","arguments":{},"signature":"signature-c"}]
            """);
        var thirdRound = Steps("""
            [{"type":"thought","signature":"thought-three"},
             {"type":"model_output","content":[{"type":"text","text":"Found it."}]}]
            """);
        var round = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream: true);
            Assert.False((bool?)request.Body!["store"]);
            Assert.Null(request.Body["previous_interaction_id"]);
            var input = request.Body["input"]!.AsArray();
            Assert.Equal(expected.Count, input.Count);
            for (var index = 0; index < expected.Count; index++)
                Assert.True(JsonNode.DeepEquals(expected[index], input[index]), $"Step {index}: expected {expected[index]}, got {input[index]}");
            return ++round switch
            {
                1 => FixtureHost.Sse(
                    """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                    """{"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Checking history."}}}""",
                    """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"thought-one"}}""",
                    """{"event_type":"step.stop","index":0}""",
                    """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"Let me look."}}""",
                    """{"event_type":"step.start","index":2,"step":{"type":"function_call","id":"fn_a","name":"lookup","arguments":{"city":"Delft"},"signature":"signature-a"}}""",
                    """{"event_type":"step.delta","index":2,"delta":{"type":"arguments_delta","arguments":"{\"city\":"}}""",
                    """{"event_type":"step.start","index":3,"step":{"type":"function_call","id":"fn_b","name":"lookup","arguments":{},"signature":"signature-b"}}""",
                    """{"event_type":"step.delta","index":3,"delta":{"type":"arguments_delta","arguments":"{\"city\":\"Leiden\"}"}}""",
                    """{"event_type":"step.delta","index":2,"delta":{"type":"arguments_delta","arguments":"\"Delft\"}"}}""",
                    """{"event_type":"step.stop","index":2}""",
                    """{"event_type":"step.stop","index":3}""",
                    Completed("""{"id":"private-google-run","status":"requires_action","steps":[{"type":"function_call","id":"fn_a","name":"lookup","signature":null,"arguments":{}}]}""")),
                2 => FixtureHost.Sse(Completed($$"""{"id":"private-google-run","status":"requires_action","steps":[{{string.Join(",", secondRound.Select(step => step.ToJsonString()))}}]}""")),
                3 => FixtureHost.Sse(Completed($$"""{"id":"private-google-run","status":"completed","steps":[{{string.Join(",", thirdRound.Select(step => step.ToJsonString()))}}],"usage":{{Usage}}}""")),
                4 => FixtureHost.Sse(Completed(Answer)),
                _ => throw new InvalidOperationException("Unexpected continuation request.")
            };
        }, services => services.AddSingleton(new ToolApprovalSigner("google-interactions-fixture-signing-secret")), liveProviders: true);

        var body = GatewayTests.Request("/api/chat", PricedModel, true);
        body["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object","properties":{"city":{"type":"string"}}}}]""");
        var history = body["messages"]!.AsArray();
        var assistantParts = new JsonArray();
        // The UI SDK appends all automatic continuations to the same assistant message.
        var assistant = new JsonObject { ["role"] = "assistant", ["id"] = "answer", ["parts"] = assistantParts };

        await ReadRound("Delft", "Leiden");
        history.Add(assistant);
        var withoutApproval = body.DeepClone();
        var unapprovedCall = withoutApproval["messages"]!.AsArray().Last()!["parts"]!.AsArray()
            .First(part => (string?)part?["type"] == "dynamic-tool")!.AsObject();
        unapprovedCall.Remove("approval");
        using (var rejected = await host.PostAsync("/api/chat", withoutApproval.ToJsonString(), ("x-google-key", "gemini-test")))
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Single(host.Requests);
        expected.AddRange(firstRound);
        expected.AddRange(Steps("""
            [{"type":"function_result","call_id":"fn_a","name":"lookup","result":[{"type":"text","text":"Result for Delft"}]},
             {"type":"function_result","call_id":"fn_b","name":"lookup","result":[{"type":"text","text":"Result for Leiden"}]}]
            """));

        await ReadRound("");
        expected.AddRange(secondRound);
        expected.AddRange(Steps("""
            [{"type":"function_result","call_id":"fn_c","name":"lookup","result":[{"type":"text","text":"No city"}]}]
            """));

        var finish = await ReadRound();
        AssertVercelUsage(finish["messageMetadata"]!);
        expected.AddRange(thirdRound);
        expected.AddRange(Steps("""[{"type":"user_input","content":[{"type":"text","text":"What else?"}]}]"""));
        history.Add(JsonNode.Parse("""{"role":"user","id":"follow-up","parts":[{"type":"text","text":"What else?"}]}"""));
        await ReadRound();
        Assert.Equal(4, host.Requests.Count);

        async Task<JsonNode> ReadRound(params string[] cities)
        {
            using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
            var wire = await GatewayTests.Success(response);
            Assert.DoesNotContain("private-google-run", wire);
            var frames = Frames(wire);
            var finish = Assert.Single(frames, frame => (string?)frame["type"] == "finish");
            Assert.Equal(cities.Length > 0 ? "tool-calls" : "stop", (string?)finish["finishReason"]);
            var calls = frames.Where(frame => (string?)frame["type"] == "tool-input-available").ToArray();
            Assert.Equal(cities.Length, calls.Length);
            foreach (var frame in frames)
            {
                switch ((string?)frame["type"])
                {
                    case "start-step": assistantParts.Add(new JsonObject { ["type"] = "step-start" }); break;
                    case "text-delta": assistantParts.Add(new JsonObject { ["type"] = "text", ["text"] = frame["delta"]!.DeepClone() }); break;
                    case "reasoning-end" when frame["providerMetadata"] is { } metadata:
                        assistantParts.Add(new JsonObject { ["type"] = "reasoning", ["text"] = "", ["state"] = "done", ["providerMetadata"] = metadata.DeepClone() });
                        break;
                    case "tool-input-available":
                        var city = cities[Array.IndexOf(calls, frame)];
                        Assert.Equal(city, (string?)frame["input"]?["city"] ?? "");
                        var approval = Assert.Single(frames, candidate => (string?)candidate["type"] == "tool-approval-request"
                            && JsonNode.DeepEquals(candidate["toolCallId"], frame["toolCallId"]));
                        Assert.StartsWith("v1.", (string?)approval["signature"]);
                        assistantParts.Add(new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = frame["toolCallId"]!.DeepClone(),
                            ["toolName"] = frame["toolName"]!.DeepClone(), ["input"] = frame["input"]!.DeepClone(),
                            ["state"] = "output-available", ["output"] = city.Length == 0 ? "No city" : $"Result for {city}",
                            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true,
                                ["signature"] = approval["signature"]!.DeepClone() } });
                        break;
                }
            }
            return finish;
        }
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/chat/completions", false)]
    public async Task Named_Google_MCP_is_forwarded_without_gateway_execution(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, stream);
            return stream ? FixtureHost.Sse(Completed(Answer)) : FixtureHost.Json(Answer);
        }, liveProviders: true);
        var body = GatewayTests.Request(route, PricedModel, stream);
        var tool = JsonNode.Parse("""{"execution":"server","server_label":"inventory","server_url":"https://inventory.example.com/mcp","headers":{"Authorization":"Bearer mcp-only","X-Region":"eu"},"allowed_tools":["lookup"],"require_approval":"never","defer_loading":false}""")!;
        var schema = new JsonObject { ["type"] = "object" };
        JsonNode descriptor;
        if (route == "/v1/responses")
        {
            tool["type"] = "mcp";
            tool["name"] = "mcp";
            body["tool_choice"] = "none";
            descriptor = tool;
        }
        else
        {
            schema["mcp"] = tool;
            descriptor = route switch
            {
                "/api/chat" => new JsonObject { ["name"] = "mcp", ["inputSchema"] = schema },
                "/v1/messages" => new JsonObject { ["name"] = "mcp", ["input_schema"] = schema },
                _ => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "mcp", ["parameters"] = schema } }
            };
        }
        body["tools"] = new JsonArray(descriptor);
        using var response = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(response));
        var outbound = Assert.Single(host.Requests).Body!;
        if (route == "/v1/responses") Assert.Equal("none", (string?)outbound["generation_config"]?["tool_choice"]);
        var wire = Assert.Single(outbound["tools"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"type":"mcp_server","name":"inventory","url":"https://inventory.example.com/mcp","headers":{"Authorization":"Bearer mcp-only","X-Region":"eu"},
             "allowed_tools":[{"mode":"validated","tools":["lookup"]}],"defer_loading":false}
            """), wire), wire?.ToJsonString());
    }

    [Fact]
    public async Task Google_hosted_search_replays_signed_steps_before_the_function_result()
    {
        var steps = JsonNode.Parse("""
            [{"type":"tool_search_call","id":"tsc_1","arguments":{"function_names":["lookup"]},"signature":"search-call"},
             {"type":"tool_search_result","call_id":"tsc_1","result":[{"type":"function","name":"lookup","parameters":{"type":"object"}}],"signature":"search-result"},
             {"type":"function_call","id":"fn_1","name":"lookup","arguments":{},"signature":"lookup-call"}]
            """)!.AsArray();
        var first = true;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            var tools = request.Body!["tools"]!.AsArray();
            Assert.True((bool?)tools[0]!["defer_loading"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"tool_search"}"""), tools[1]));
            if (first)
            {
                first = false;
                return FixtureHost.Sse(steps.Select((step, i) => $$"""{"event_type":"step.start","index":{{i}},"step":{{step!.ToJsonString()}}}""")
                    .Append(Completed("""{"id":"private-google-run","status":"requires_action"}""")).ToArray());
            }
            var input = request.Body["input"]!.AsArray();
            Assert.Equal(5, input.Count);
            for (var i = 0; i < steps.Count; i++) Assert.True(JsonNode.DeepEquals(steps[i], input[i + 1]), input[i + 1]?.ToJsonString());
            Assert.Equal("fn_1", (string?)input[4]!["call_id"]);
            return FixtureHost.Sse(Completed(Answer));
        }, liveProviders: true);
        var body = SearchRequest("""{"type":"tool_search"}""");
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Equal("lookup", (string?)Assert.Single(frames, f => (string?)f["type"] == "tool-input-available" && (bool?)f["providerExecuted"] != true)["toolName"]);
        ContinueSearchRequest(body, frames, JsonValue.Create("Found"), approved: true);
        using var continuation = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("From Gemini", await GatewayTests.Success(continuation));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Google_client_search_returns_only_approved_request_function_schemas(bool approved)
    {
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            var declaration = Assert.Single(request.Body!["tools"]!.AsArray());
            Assert.Equal("client", (string?)declaration!["execution"]);
            if (++rounds == 1) return FixtureHost.Json("""
                {"id":"private-google-run","status":"requires_action","steps":[{"type":"function_call","id":"find_1","name":"search_tool_registry","arguments":{"query":"lookup"},"signature":"search-signature"}]}
                """);
            var input = request.Body["input"]!.AsArray();
            Assert.Equal("search-signature", (string?)input[1]!["signature"]);
            var result = input[2]!;
            Assert.Equal("function_result", (string?)result["type"]);
            Assert.Equal("find_1", (string?)result["call_id"]);
            Assert.Equal("search_tool_registry", (string?)result["name"]);
            if (approved)
            {
                return FixtureHost.Json("""
                    {"id":"private-google-run","status":"requires_action","steps":[{"type":"function_call","id":"lookup_1","name":"lookup","arguments":{},"signature":"lookup-signature"}]}
                    """);
            }
            return FixtureHost.Sse(Completed(Answer));
        }, services => services.AddSingleton(new ToolApprovalSigner("google-interactions-fixture-signing-secret")), liveProviders: true);
        var body = SearchRequest("""{"type":"tool_search","execution":"client","name":"search_tool_registry","description":"Search the tool registry","parameters":{"type":"object"}}""");
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Equal("search_tool_registry", (string?)Assert.Single(frames, f => (string?)f["type"] == "tool-input-available")["toolName"]);
        ContinueSearchRequest(body, frames, approved ? JsonNode.Parse("""
            [{"type":"function","name":"lookup","parameters":{"type":"string"}},{"type":"function","name":"not_in_registry"}]
            """) : null, approved);
        using var continuation = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-google-key", "gemini-test"));
        var wire = await GatewayTests.Success(continuation);
        Assert.Contains(approved ? "\"toolName\":\"lookup\"" : "From Gemini", wire);
        Assert.Equal(2, host.Requests.Count);
        var selected = Assert.Single(host.Requests.Last().Body!["input"]![2]!["result"]!.AsArray())!;
        if (approved)
        {
            Assert.Equal("function", (string?)selected["type"]);
            Assert.Equal("lookup", (string?)selected["name"]);
            Assert.Equal("Look up a record", (string?)selected["description"]);
            Assert.Equal("object", (string?)selected["parameters"]!["type"]);
        }
        else Assert.Equal("text", (string?)selected["type"]);
    }

    [Theory]
    [InlineData("/api/chat", false)]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    public async Task Google_preserves_hosted_MCP_deferral_independently_of_native_search(string route, bool search)
    {
        var body = GatewayTests.Request(route, PricedModel, true);
        var server = JsonNode.Parse("""{"server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"}""")!;
        var mcp = route == "/api/chat" ? new JsonObject { ["name"] = "mcp", ["inputSchema"] = new JsonObject { ["type"] = "object", ["mcp"] = server } } : server;
        if (route != "/api/chat") { mcp["name"] = "mcp"; mcp["type"] = "mcp"; }
        body["tools"] = new JsonArray(mcp);
        if (search)
        {
            const string native = """{"type":"tool_search"}""";
            if (route == "/api/chat") body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["tools"] = new JsonArray(JsonNode.Parse(native)) } };
            else body["tools"]!.AsArray().Add(JsonNode.Parse(native));
        }
        await using var host = await FixtureHost.StartAsync(request =>
        {
            AssertInteraction(request, true);
            var tools = request.Body!["tools"]!.AsArray();
            Assert.Equal(search, tools.Any(tool => (string?)tool?["type"] == "tool_search"));
            Assert.DoesNotContain(tools, tool => (string?)tool?["name"] == "client_tool_search");
            Assert.True((bool?)Assert.Single(tools, tool => ((string?)tool?["name"]) == "lookup")!["defer_loading"]);
            return FixtureHost.Sse(Completed(Answer));
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new()
                { AllowUnreviewedResults = true, ToolNames = new HashSet<string> { "lookup" } }),
                CreateMcpHandler: _ => new HostedToolTests.McpFixture(() => throw new InvalidOperationException("Discovery must not execute the tool."))));
        }, liveProviders: true);
        using var response = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        await GatewayTests.Success(response);
        Assert.Single(host.Requests);
    }

    private static JsonObject SearchRequest(string search)
    {
        var body = GatewayTests.Request("/api/chat", PricedModel, true);
        body["tools"] = JsonNode.Parse("""[{"name":"lookup","description":"Look up a record","defer_loading":true,"inputSchema":{"type":"object"}}]""");
        body["providerMetadata"] = new JsonObject { ["google"] = new JsonObject { ["tools"] = new JsonArray(JsonNode.Parse(search)) } };
        return body;
    }

    private static void ContinueSearchRequest(JsonObject body, JsonNode[] frames, JsonNode? output, bool approved)
    {
        var parts = new JsonArray(new JsonObject { ["type"] = "step-start" });
        var call = Assert.Single(frames, f => (string?)f["type"] == "tool-input-available" && (bool?)f["providerExecuted"] != true);
        var approval = Assert.Single(frames, f => (string?)f["type"] == "tool-approval-request");
        parts.Add(new JsonObject { ["type"] = "dynamic-tool", ["state"] = approved ? "output-available" : "output-denied",
            ["toolCallId"] = call["toolCallId"]!.DeepClone(), ["toolName"] = call["toolName"]!.DeepClone(), ["input"] = call["input"]!.DeepClone(),
            ["output"] = output, ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = approved,
                ["signature"] = approval["signature"]?.DeepClone() } });
        foreach (var reasoning in frames.Where(frame => (string?)frame["type"] == "reasoning-end" && frame["providerMetadata"] is not null))
            parts.Add(new JsonObject { ["type"] = "reasoning", ["text"] = "", ["state"] = "done", ["providerMetadata"] = reasoning["providerMetadata"]!.DeepClone() });
        body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "tool-turn", ["parts"] = parts });
    }

    private static async Task<string> Post(FixtureHost host, string route, string model, bool stream, bool includeUsage = false)
    {
        var request = GatewayTests.Request(route, model, stream);
        if (includeUsage) request["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var response = await host.PostAsync(route, request.ToJsonString(), ("x-google-key", "gemini-test"));
        return await GatewayTests.Success(response);
    }

    private static string AnswerWithUsage(string? usage)
    {
        var answer = JsonNode.Parse(Answer)!;
        answer["usage"] = usage is null ? null : JsonNode.Parse(usage);
        return answer.ToJsonString();
    }

    private static string Completed(string answer) => "{\"event_type\":\"interaction.completed\",\"interaction\":" + answer + "}";

    private static JsonNode[] Frames(string sse) => sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();

    private static JsonNode FinishMetadata(string sse) => Assert.Single(Frames(sse), node => (string?)node["type"] == "finish")["messageMetadata"]!;

    private static void AssertVercelUsage(JsonNode metadata)
    {
        Assert.Equal(100, (int?)metadata["usage"]?["promptTokens"]);
        Assert.Equal(40, (int?)metadata["usage"]?["completionTokens"]);
        Assert.Equal(140, (int?)metadata["usage"]?["totalTokens"]);
    }

    private static void AssertEstimate(JsonNode? metrics)
    {
        Assert.Equal(Cost, (decimal?)metrics?["cost"]);
        Assert.False(metrics!.AsObject().ContainsKey("currency"));
        Assert.False(metrics.AsObject().ContainsKey("estimated"));
    }

    private static void AssertInteraction(FixtureHost.UpstreamRequest request, bool stream)
    {
        Assert.Equal("generativelanguage.googleapis.com", request.Host);
        Assert.Equal("/v1beta/interactions", request.Path);
        Assert.Equal("2026-05-20", request.Headers["Api-Revision"]);
        Assert.Equal("gemini-test", request.Headers["x-goog-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("x-openai-key"));
        Assert.Equal(stream, request.Stream);
        Assert.Equal(stream, (bool?)request.Body?["stream"]);
    }
}
