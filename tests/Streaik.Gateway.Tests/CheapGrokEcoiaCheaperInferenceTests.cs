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
                FixtureHost.Json("""{"data":[{"id":"nova","context_length":8192,"max_output_tokens":512,"type":"chat"},{"id":"motion","capabilities":{"video":"true"}},{"id":"canvas","endpoint":"/v1/images/edits"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key("cheapgrok"), Key("ecoia"), Key("cheaperinference"));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(model => model!["id"]!.GetValue<string>());
        Assert.Equal("grok", models["cheapgrok/vendor/grok"]!["owned_by"]!.GetValue<string>());
        Assert.Equal("image", models["ecoia/gpt-image-2"]!["type"]!.GetValue<string>());
        Assert.Equal("image", models["cheaperinference/canvas"]!["type"]!.GetValue<string>());
        Assert.Equal("video", models["cheaperinference/motion"]!["type"]!.GetValue<string>());
        Assert.Equal(8192, models["cheaperinference/nova"]!["context_window"]!.GetValue<int>());
        Assert.Equal(512, models["cheaperinference/nova"]!["max_tokens"]!.GetValue<int>());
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
    [InlineData("cheapgrok", "/v1/chat/completions")]
    [InlineData("ecoia", "/v1/chat")]
    [InlineData("cheaperinference", "/v1/chat/completions")]
    public async Task VercelChatKeepsTheSourceChatBackendAndNativeOptions(string id, string upstream)
    {
        await using var host = await Start(request =>
        {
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
            Assert.False(request.Body["generate_audio"]!.GetValue<bool>());
            Assert.Equal(7, request.Body["native"]!["steps"]![0]!.GetValue<int>());
            return FixtureHost.Json("""
                {"created":1700000000,"videos":[{"b64_json":"AQID","diagnostics":{"phase":"done"}},{"url":"https://cdn.example/movie.webm?sig=private"}],"cheaper_inference":{"request_id":"v-1","details":[true]}}
                """);
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"cheaperinference/motion","prompt":"video","generateAudio":false,"providerOptions":{"cheaperinference":{"native":{"steps":[7]},"prompt":"ignored"}}}
            """, Key("cheaperinference"));
        var job = await Read(start);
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
        Assert.Equal("v-1", metadata["cheaper_inference"]!["request_id"]!.GetValue<string>());
        Assert.Equal("done", metadata["videos"]![0]!["diagnostics"]!["phase"]!.GetValue<string>());
        Assert.Null(metadata["videos"]![0]!["b64_json"]);
    }

    private static (string, string) Key(string id) => ($"x-{id}-key", $"fixture-{id}");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddStreaikReferences(), cheapGrokEcoiaCheaperInference: true);

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonNode.Parse(body)!;
    }
}
