using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class CheapGrokEcoiaCheaperInferenceTests
{
    [Fact]
    public async Task DiscoversPublicStaticAndBearerAuthenticatedModels()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("cheapgrok.com", "/v1/models") when !request.Headers.ContainsKey("Authorization") =>
                FixtureHost.Json("""{"data":[{"id":"vendor/grok","owned_by":"grok"}]}"""),
            ("api.cheaperinference.com", "/v1/models") when request.Headers.GetValueOrDefault("Authorization") == "Bearer fixture-cheaperinference" =>
                FixtureHost.Json("""
                    {"data":[{"id":"nova","context_length":8192,"max_output_tokens":512,"supported_endpoints":["/v1/chat/completions","/v1/responses","/v1/decisions"],"capabilities":{"video":true},"pricing":{"currency":"USD","input_per_million":"2.000000","output_per_million":"3.000000"}},
                    {"id":"motion","supported_endpoints":["/v1/videos/generations"]},{"id":"canvas","supported_endpoints":["/v1/images/edits"]},
                    {"id":"audio","supported_endpoints":["/v1/audio/transcriptions","/v1/audio/translations"]},{"id":"not-supported","supported_endpoints":["/v1/realtime"]}]}
                    """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key("cheapgrok"), Key("ecoia"), Key("cheaperinference"));
        var catalog = (await Read(response))["data"]!.AsArray();
        var models = catalog.Where(model => (string?)model!["type"] != "decision").ToDictionary(model => model!["id"]!.GetValue<string>());
        Assert.Equal("grok", models["cheapgrok/vendor/grok"]!["owned_by"]!.GetValue<string>());
        Assert.Equal("image", models["ecoia/gpt-image-2"]!["type"]!.GetValue<string>());
        Assert.Equal("image", models["cheaperinference/canvas"]!["type"]!.GetValue<string>());
        Assert.Equal("video", models["cheaperinference/motion"]!["type"]!.GetValue<string>());
        Assert.Equal(8192, models["cheaperinference/nova"]!["context_window"]!.GetValue<int>());
        Assert.Equal(512, models["cheaperinference/nova"]!["max_tokens"]!.GetValue<int>());
        Assert.Equal(0.000002m, (decimal?)models["cheaperinference/nova"]!["pricing"]!["input"]);
        Assert.Equal("translate", (string?)models["cheaperinference/audio"]!["tags"]![0]);
        Assert.DoesNotContain("cheaperinference/not-supported", models.Keys);
        Assert.Contains(catalog, model => (string?)model?["id"] == "cheaperinference/nova" && (string?)model?["type"] == "decision");
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.ecoia.ai");
    }

    [Theory]
    [InlineData("cheapgrok", "cheapgrok.com", "/v1/chat/completions")]
    [InlineData("ecoia", "api.ecoia.ai", "/v1/chat")]
    [InlineData("cheaperinference", "api.cheaperinference.com", "/v1/chat/completions")]
    public async Task NativeChatPassesScopedOptionsAndStreamsRawFields(string id, string hostName, string path)
    {
        await using var host = await Start(request =>
        {
            if (id == "cheaperinference" && request.Path == "/v1/models") return EmptyCatalog();
            Assert.Equal((hostName, path), (request.Host, request.Path));
            Assert.Equal($"Bearer fixture-{id}", request.Headers["Authorization"]);
            Assert.Equal("vendor/text", request.Body!["model"]!.GetValue<string>());
            Assert.True(request.Body["native_trace"]!["steps"]![0]!.GetValue<bool>());
            Assert.Null(request.Body[id]);
            return FixtureHost.Reply(request with { Path = "/v1/chat/completions" });
        });
        foreach (var stream in new[] { false, true })
        {
            using var response = await host.PostAsync("/v1/chat/completions", $$$$"""
                {"model":"{{{{id}}}}/vendor/text","messages":[{"role":"user","content":"test"}],"stream":{{{{stream.ToString().ToLowerInvariant()}}}},
                 "{{{{id}}}}":{"model":"not-the-routed-model","native_trace":{"steps":[true]}}}
                """, Key(id));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            Assert.Contains("future_response", body);
            Assert.Contains("hello", body);
            if (stream) Assert.Contains("[DONE]", body);
        }
    }

    [Theory]
    [InlineData("cheapgrok", "/v1/responses", "/v1/chat/completions")]
    [InlineData("ecoia", "/v1/messages", "/v1/chat")]
    [InlineData("cheaperinference", "/v1/responses", "/v1/responses")]
    [InlineData("cheaperinference", "/v1/messages", "/v1/messages")]
    public async Task ResponsesAndMessagesUseTheExistingNativeOrBridgedRoutes(string id, string route, string upstream)
    {
        await using var host = await Start(request =>
        {
            if (id == "cheaperinference" && request.Path == "/v1/models") return EmptyCatalog();
            Assert.Equal(upstream, request.Path);
            Assert.Equal("text-model", request.Body!["model"]!.GetValue<string>());
            Assert.True(request.Body["trace"]!["deep"]![0]!.GetValue<bool>());
            if (upstream == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request with { Path = upstream == "/v1/chat" ? "/v1/chat/completions" : upstream });
        });
        foreach (var stream in new[] { "false", "true" })
        {
            var input = route == "/v1/responses" ? "\"input\":\"test\"" : "\"messages\":[{\"role\":\"user\",\"content\":\"test\"}],\"max_tokens\":16";
            using var response = await host.PostAsync(route, $$$$"""
                {"model":"{{{{id}}}}/text-model",{{{{input}}}},"stream":{{{{stream}}}},"{{{{id}}}}":{"trace":{"deep":[true]}}}
                """, Key(id));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            Assert.Contains("hello", body);
            if (id == "cheaperinference")
                Assert.Contains(route == "/v1/messages" && stream == "true" ? "future_content" : "future_response", body);
        }
    }

    [Theory]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    public async Task ApiChatUsesCatalogAdvertisedProtocol(string path)
    {
        await using var host = await Start(request => request.Path == "/v1/models"
            ? FixtureHost.Json($$"""{"data":[{"id":"native-only","endpoint":"{{path}}","supported_endpoints":["{{path}}"]}]}""")
            : request.Path == path ? FixtureHost.Reply(request) : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync("/api/chat", """
            {"id":"chat","model":"cheaperinference/native-only","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"test"}]}]}
            """, Key("cheaperinference"));
        Assert.Contains("hello", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests, request => request.Path == path);
    }

    [Theory]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    public async Task NativeTextNormalizesBufferedAndTerminalBilling(string route, bool stream)
    {
        const string bill = """{"status":"settled","billed_cost_usd":"0.012345","currency":"USD"}""";
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/models") return EmptyCatalog();
            if (route == "/v1/responses")
            {
                Assert.False((bool?)request.Body!["store"]);
                Assert.Equal("a-call", (string?)request.Body["input"]![0]!["call_id"]);
                const string result = """{"id":"resp_1","object":"response","status":"incomplete","model":"text","store":false,"output":[],"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11}}""";
                var body = result[..^1] + ",\"request_id\":\"billed-request\",\"billing\":" + bill + "}";
                return stream ? FixtureHost.Sse($$"""{"type":"response.incomplete","sequence_number":1,"response":{{body}}}""") : FixtureHost.Json(body);
            }
            if (stream)
                return FixtureHost.Sse(FixtureHost.MessageStart,
                    FixtureHost.MessageDelta[..^1] + ",\"request_id\":\"billed-request\",\"billing\":" + bill + "}", FixtureHost.MessageStop);
            return FixtureHost.Json($$$"""{"id":"msg_1","type":"message","model":"text","role":"assistant","content":[],"usage":{"input_tokens":8,"output_tokens":3},"request_id":"billed-request","billing":{{{bill}}}}""");
        });
        var body = route == "/v1/responses" ? """
            {"model":"cheaperinference/text","store":false,"input":[{"type":"function_call_output","call_id":"a-call","output":"{}"}]}
            """ : """{"model":"cheaperinference/text","messages":[{"role":"user","content":"test"}],"max_tokens":16}""";
        var request = JsonNode.Parse(body)!;
        request["stream"] = stream;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("cheaperinference"));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var frames = stream ? wire.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])).ToArray()
            : [JsonNode.Parse(wire)];
        Assert.Contains(frames, frame => (decimal?)((frame?["response"] ?? frame)?["metadata"]?["gateway"]?["cost"]) == 0.012345m);
        Assert.Contains("billed-request", wire);
    }

    [Theory]
    [InlineData(true, "0.000000")]
    [InlineData(false, "0.000005")]
    public async Task NativeChatReconcilesSettledChargesAndEstimatesWithoutUsageScope(bool settled, string expected)
    {
        const string requestId = "6f1c2a9e-3b4d-4c5e-8f70-1a2b3c4d5e6f";
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/models") return FixtureHost.Json("""
                {"data":[{"id":"metered","supported_endpoints":["/v1/chat/completions"],"pricing":{"currency":"USD","input_per_million":"1.0","output_per_million":"1.0"}}]}
                """);
            if (request.Path == $"/v1/usage/requests?request_ids={requestId}") return settled
                ? FixtureHost.Json($$$"""{"data":[{"request_id":"{{{requestId}}}","currency":"USD","billing":{"status":"cached","billed_cost_usd":"0.000000"}}]}""")
                : new HttpResponseMessage(HttpStatusCode.Forbidden);
            Assert.Equal("/v1/chat/completions", request.Path);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"metered","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"metered","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}

                data: [DONE]


                """, System.Text.Encoding.UTF8, "text/event-stream") };
            response.Headers.Add("x-ci-request-id", requestId);
            return response;
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"cheaperinference/metered","messages":[{"role":"user","content":"test"}],"stream":true,"stream_options":{"include_usage":true}}
            """, Key("cheaperinference"));
        var frames = await response.Content.ReadAsStringAsync();
        Assert.Contains("[DONE]", frames);
        var chunks = frames.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])).ToArray();
        var usage = Assert.Single(chunks, item => item?["usage"] is not null);
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), (decimal?)usage?["metadata"]?["gateway"]?["cost"]);
        Assert.Single(host.Requests, request => request.Path == $"/v1/usage/requests?request_ids={requestId}");
    }

    [Theory]
    [InlineData("cheapgrok", "/v1/chat/completions")]
    [InlineData("ecoia", "/v1/chat")]
    [InlineData("cheaperinference", "/v1/chat/completions")]
    public async Task VercelChatKeepsTheSourceChatBackendAndNativeOptions(string id, string upstream)
    {
        await using var host = await Start(request =>
        {
            if (id == "cheaperinference" && request.Path == "/v1/models")
                return FixtureHost.Json("""{"data":[{"id":"text-model","supported_endpoints":["/v1/chat/completions"]}]}""");
            Assert.Equal(upstream, request.Path);
            Assert.True(request.Stream);
            Assert.Equal("text-model", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("kept", request.Body["trace"]!["details"]![0]!.GetValue<string>());
            return FixtureHost.Reply(request with { Path = "/v1/chat/completions" });
        });
        using var response = await host.PostAsync("/api/chat", $$"""
            {"id":"chat","model":"{{id}}/text-model","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"test"}]}],
             "providerMetadata":{"{{id}}":{"trace":{"details":["kept"]} } } }
            """, Key(id));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
    }

    [Fact]
    public async Task EcoiaTranslatesVercelImageEditsAndEmitsAllNativeCompletionEvents()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.ecoia.ai", "/v1/image"), (request.Host, request.Path));
            Assert.Equal("gpt-image-2", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("wide", request.Body["settings"]!["aspectRatio"]!.GetValue<string>());
            Assert.Equal(9, request.Body["settings"]!["native"]![0]!.GetValue<int>());
            Assert.Equal("test", request.Body["messages"]![0]!["content"]![0]!["text"]!.GetValue<string>());
            if (request.Body["messages"]![0]!["content"]!.AsArray().Count > 1)
            {
                Assert.Equal("https://inputs.example/image.png", request.Body["messages"]![0]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>());
                Assert.Equal("data:image/png;base64,AQI=", request.Body["messages"]![0]!["content"]![2]!["image_url"]!["url"]!.GetValue<string>());
            }
            return FixtureHost.Json("""{"success":true,"images":["AQID","BAUG"],"usage":{"inputTokens":3,"outputTokens":4},"trace":{"stages":["done"]},"apiKey":"fixture-ecoia"}""");
        });
        using var edit = await host.PostAsync("/api/images", """
            {"model":"ecoia/gpt-image-2","prompt":"test","aspectRatio":"wide","seed":8,
             "files":[{"type":"url","url":"https://inputs.example/image.png"}],"mask":{"type":"file","data":"AQI=","mediaType":"image/png"},
             "providerOptions":{"ecoia":{"settings":{"native":[9]},"messages":[]}}}
            """, Key("ecoia"));
        var image = await Read(edit);
        Assert.Equal(2, image["images"]!.AsArray().Count);
        Assert.Equal("done", image["providerMetadata"]!["ecoia"]!["trace"]!["stages"]![0]!.GetValue<string>());
        Assert.Null(image["providerMetadata"]!["ecoia"]!["apiKey"]);
        Assert.Equal(7, image["usage"]!["totalTokens"]!.GetValue<int>());
        Assert.Contains("mask", image["warnings"]!.ToJsonString());

        using var stream = await host.PostAsync("/v1/images/generations", """
            {"model":"ecoia/gpt-image-2","prompt":"test","stream":true,"ecoia":{"settings":{"aspectRatio":"wide","native":[9]}}}
            """, Key("ecoia"));
        var frames = await stream.Content.ReadAsStringAsync();
        Assert.True(stream.IsSuccessStatusCode, frames);
        Assert.Contains("AQID", frames);
        Assert.Contains("BAUG", frames);
        Assert.Equal(2, frames.Split('\n').Count(line => line.TrimEnd() == "event: image_generation.completed"));
        Assert.Contains("stages", frames);
    }

    [Fact]
    public async Task CheaperInferenceAcceptsJsonAndMultipartImageEdits()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.cheaperinference.com", "/v1/images/edits"), (request.Host, request.Path));
            if (request.Body is { } json)
            {
                Assert.Equal("canvas", json["model"]!.GetValue<string>());
                Assert.Equal("https://inputs.example/test.png", json["input_references"]![0]!.GetValue<string>());
                Assert.Equal(3, json["native"]!["steps"]![0]!.GetValue<int>());
                Assert.Null(json["stream"]);
            }
            else
            {
                Assert.Contains("filename=edit.png", request.RawBody);
                Assert.Contains("\"steps\":[3]", request.RawBody);
            }
            return FixtureHost.Json("""{"created":1700000000,"data":[{"base64":"AQID","revised_prompt":"revised","native_details":{"nested":[1]}}],"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5},"ledger":{"id":"img-1"}}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"cheaperinference/canvas","prompt":"edit","images":[{"image_url":"https://inputs.example/test.png"}],
             "cheaperinference":{"native":{"steps":[3]},"model":"ignore"}}
            """, Key("cheaperinference"));
        var image = await Read(response);
        Assert.Equal("AQID", image["data"]![0]!["b64_json"]!.GetValue<string>());
        var upstream = image["providerMetadata"]!["cheaperinference"]!;
        Assert.Equal(1, upstream["data"]![0]!["native_details"]!["nested"]![0]!.GetValue<int>());
        Assert.Null(upstream["data"]![0]!["base64"]);
        Assert.Equal(2, image["usage"]!["input_tokens"]!.GetValue<int>());

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("cheaperinference/canvas"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("""{"native":{"steps":[3]}}"""), "cheaperinference");
        form.Add(new ByteArrayContent([1, 2, 3]), "image", "edit.png");
        using var upload = await host.PostFormAsync("/v1/images/edits", form, Key("cheaperinference"));
        Assert.Equal("img-1", (await Read(upload))["providerMetadata"]!["cheaperinference"]!["ledger"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task CheaperInferenceStreamsCompletedImagesWithoutForwardingStreamFlagsOrDeliveryCredentials()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([4, 5, 6]) };
            }
            Assert.Equal(("api.cheaperinference.com", "/v1/images/generations"), (request.Host, request.Path));
            Assert.Equal("canvas", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("b64_json", request.Body["response_format"]!.GetValue<string>());
            Assert.Equal(2, request.Body["n"]!.GetValue<int>());
            Assert.Equal(4, request.Body["native"]![0]!.GetValue<int>());
            Assert.Null(request.Body["stream"]);
            Assert.Null(request.Body["partial_images"]);
            return FixtureHost.Json("""
                {"data":[{"b64_json":"AQID"},{"url":"https://cdn.example/image.png?sig=private","extra":{"batch":2}}]}
                """);
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"cheaperinference/canvas","prompt":"draw","stream":true,"partial_images":1,"n":2,"cheaperinference":{"native":[4]}}
            """, Key("cheaperinference"));
        var frames = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, frames);
        Assert.Equal(2, frames.Split('\n').Count(line => line.TrimEnd() == "event: image_generation.completed"));
        Assert.Contains("AQID", frames);
        Assert.Contains("BAUG", frames);
        Assert.Contains("batch", frames);
        Assert.DoesNotContain("sig=private", frames);
    }

    [Fact]
    public async Task CheaperInferenceVideoStatusUsesAnOpaqueHandleAndKeepsNativeMetadata()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([4, 5, 6]) };
            }
            Assert.Equal(("api.cheaperinference.com", "/v1/videos/generations"), (request.Host, request.Path));
            Assert.Equal("motion", request.Body!["model"]!.GetValue<string>());
            Assert.False(request.Body["audio"]!.GetValue<bool>());
            Assert.Equal(4, (int?)request.Body["duration_seconds"]);
            Assert.Equal("https://inputs.example/seed.png", (string?)request.Body["image_url"]);
            Assert.Equal("data:image/png;base64,AQI=", (string?)request.Body["input_references"]![0]);
            Assert.Equal(7, request.Body["native"]!["steps"]![0]!.GetValue<int>());
            return FixtureHost.Json("""
                {"id":"video-1","status":"completed","created":1700000000,"videos":[{"b64_video":"AQID","diagnostics":{"phase":"done"}},{"url":"https://cdn.example/movie.webm?sig=private"}],"request_id":"v-1","billing":{"status":"settled","currency":"USD","billed_cost_usd":"0.012345"}}
                """);
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"cheaperinference/motion","prompt":"video","duration":4,"generateAudio":false,
             "image":{"type":"url","url":"https://inputs.example/seed.png"},"inputReferences":[{"type":"file","mediaType":"image/png","data":"AQI="}],
             "providerOptions":{"cheaperinference":{"native":{"steps":[7]},"prompt":"ignored"}}}
            """, Key("cheaperinference"));
        var job = await Read(start);
        Assert.Equal(0.012345m, (decimal?)job["providerMetadata"]!["gateway"]!["cost"]);
        var operation = job["operation"]!.GetValue<string>();
        Assert.StartsWith("cheaperinference/", operation);
        Assert.True(operation.Length < 1024);
        Assert.DoesNotContain("civ1_", operation);
        Assert.DoesNotContain("sig=private", job.ToJsonString());
        using var wrongKey = await host.GetAsync($"/api/videos/{operation}", ("x-cheaperinference-key", "different-key"));
        Assert.Equal(HttpStatusCode.NotFound, wrongKey.StatusCode);
        using var status = await host.GetAsync($"/api/videos/{operation}", Key("cheaperinference"));
        var result = await Read(status);
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.Equal("AQID", result["videos"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("video/webm", result["videos"]![1]!["mediaType"]!.GetValue<string>());
        Assert.Equal("BAUG", result["videos"]![1]!["data"]!.GetValue<string>());
        var metadata = result["providerMetadata"]!["cheaperinference"]!;
        Assert.Equal("v-1", metadata["request_id"]!.GetValue<string>());
        Assert.Equal("done", metadata["videos"]![0]!["diagnostics"]!["phase"]!.GetValue<string>());
        Assert.Null(metadata["videos"]![0]!["b64_video"]);
    }

    private static (string, string) Key(string id) => ($"x-{id}-key", $"fixture-{id}");

    private static HttpResponseMessage EmptyCatalog() => FixtureHost.Json("""{"data":[]}""");

    [Fact]
    public async Task CheaperInferenceEmbedsReranksAndDecidesWithNativePayloads()
    {
        await using var host = await Start(request =>
        {
            const string billing = """{"status":"settled","currency":"USD","billed_cost_usd":"0.000123"}""";
            switch (request.Path)
            {
                case "/v1/embeddings":
                    Assert.Equal("embed", (string?)request.Body!["model"]);
                    return FixtureHost.Json($$"""{"data":[{"index":0,"object":"embedding","embedding":[0.5]}],"model":"embed","usage":{"prompt_tokens":2,"total_tokens":2},"billing":{{billing}},"request_id":"embed-id"}""");
                case "/v1/rerank":
                    Assert.Equal("one", (string?)request.Body!["documents"]![0]!["title"]);
                    Assert.Equal("title", (string?)request.Body["rank_fields"]![0]);
                    return FixtureHost.Json($$$"""{"id":"rank-id","results":[{"index":0,"relevance_score":0.5}],"meta":{"billed_units":{"search_units":1}},"billing":{{{billing}}}}""");
                case "/v1/decisions":
                    Assert.Equal("predicate", (string?)request.Body!["questions"]![0]!["type"]);
                    var name = request.Body["questions"]![0]!["name"]?.ToJsonString() ?? "null";
                    return FixtureHost.Json($$$"""{"id":"decision-id","model":"decide","answers":[{"type":"predicate","name":{{{name}}},"probability":0.75}],"usage":{"input_tokens":3,"output_tokens":0,"total_tokens":3,"input_tokens_details":{"cached_tokens":0,"cache_write_tokens":0},"output_tokens_details":{"reasoning_tokens":0}},"billing":{{{billing}}}}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        var key = Key("cheaperinference");
        using var nativeEmbed = await host.PostAsync("/v1/embeddings", """{"model":"cheaperinference/embed","input":[1,2]}""", key);
        Assert.Equal("embed-id", (string?)(await Read(nativeEmbed))["request_id"]);
        using var sdkEmbed = await host.PostAsync("/api/embeddings", """{"model":"cheaperinference/embed","values":["test"]}""", key);
        Assert.Equal(0.000123m, (decimal?)(await Read(sdkEmbed))["providerMetadata"]!["gateway"]!["cost"]);
        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"cheaperinference/rank","query":"find","documents":{"type":"object","values":[{"title":"one"}]},"topN":1,"providerOptions":{"cheaperinference":{"rank_fields":["title"]}}}
            """, key);
        Assert.Equal(0.000123m, (decimal?)(await Read(rerank))["providerMetadata"]!["gateway"]!["cost"]);
        using var nativeDecision = await host.PostAsync("/v1/decisions", """
            {"model":"cheaperinference/decide","input":"test","questions":[{"type":"predicate","instructions":"Check"}]}
            """, key);
        Assert.Equal("0.000123", (string?)(await Read(nativeDecision))["billing"]!["billed_cost_usd"]);
        using var sdkDecision = await host.PostAsync("/api/decisions", """
            {"model":"cheaperinference/decide","state":[{"type":"text","text":"test"}],"questions":{"flag":{"type":"boolean","instructions":"Check"}}}
            """, key);
        Assert.Equal(0.000123m, (decimal?)(await Read(sdkDecision))["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task CheaperInferenceAcceptsBinarySpeechAndFileUrlTranscripts()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/models") return FixtureHost.Json("""
                {"data":[{"id":"asr","supported_endpoints":["/v1/audio/transcriptions","/v1/audio/translations"]}]}
                """);
            HttpResponseMessage result;
            if (request.Path == "/v1/audio/speech")
            {
                Assert.Equal("hello", (string?)request.Body!["input"]);
                Assert.Equal(5000, (int?)request.Body["music_length_ms"]);
                result = new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                result.Content.Headers.ContentType = new("audio/mpeg");
            }
            else
            {
                Assert.Contains("name=file_url", request.RawBody);
                Assert.Contains("https://inputs.example/test.wav", request.RawBody);
                Assert.DoesNotContain("filename=", request.RawBody);
                if (request.Path == "/v1/audio/transcriptions")
                {
                    Assert.Contains("timestamp_granularities[]", request.RawBody);
                    result = FixtureHost.Json("""{"text":"hello","words":[{"word":"hello","start":0,"end":0.5}]}""");
                }
                else
                {
                    Assert.Equal("/v1/audio/translations", request.Path);
                    result = FixtureHost.Json("""{"text":"translated","duration":1.25}""");
                }
            }
            result.Headers.Add("x-ci-billed-cost-usd", "0.000321");
            return result;
        });
        var key = Key("cheaperinference");
        using var nativeSpeech = await host.PostAsync("/v1/audio/speech", """
            {"model":"cheaperinference/speech","input":"hello","music_length_ms":5000}
            """, key);
        Assert.Equal(new byte[] { 1, 2, 3 }, await nativeSpeech.Content.ReadAsByteArrayAsync());
        Assert.Equal("0.000321", Assert.Single(nativeSpeech.Headers.GetValues("x-ci-billed-cost-usd")));
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"cheaperinference/speech","text":"hello","providerOptions":{"cheaperinference":{"music_length_ms":5000}}}
            """, key);
        Assert.Equal(0.000321m, (decimal?)(await Read(speech))["providerMetadata"]!["gateway"]!["cost"]);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("cheaperinference/asr"), "model");
        form.Add(new StringContent("https://inputs.example/test.wav"), "file_url");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, key);
        Assert.Equal("hello", (string?)(await Read(transcription))["words"]![0]!["word"]);
        using var translation = await host.PostAsync("/api/transcriptions", """
            {"model":"cheaperinference/asr/translate","audio":"https://inputs.example/test.wav","mediaType":"audio/wav"}
            """, key);
        var translated = await Read(translation);
        Assert.Equal("translated", (string?)translated["text"]);
        Assert.Equal(0.000321m, (decimal?)translated["providerMetadata"]!["gateway"]!["cost"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddStreaikReferences(), cheapGrokEcoiaCheaperInference: true);

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonNode.Parse(body)!;
    }
}
