using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class ChainHubAkiAI302Tests
{
    private static readonly (string, string) ChainHub = ("X-ChainHub-Key", "fixture-chain");
    private static readonly (string, string) Aki = ("X-Aki-Key", "fixture-aki");
    private static readonly (string, string) AI302 = ("X-302AI-Key", "fixture-302");

    [Fact]
    public async Task Model_discovery_preserves_native_slashes_and_types()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.chainhub.tech", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"publisher/large","context_length":32768}]}"""),
            ("aki.io", "/openai/v1/models") => FixtureHost.Json("""{"data":[{"id":"router/llm"},{"id":"flux2_klein"}]}"""),
            ("api.302.ai", "/v1/models") => FixtureHost.Json("""[{"id":"whisper-1"},{"id":"gpt-image-1"},{"id":"tts-1"},{"id":"veo-3"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", ChainHub, Aki, AI302);
        var models = (await Body(response))["data"]!.AsArray();
        var chain = Assert.Single(models, item => Id(item) == "chainhub/publisher/large")!;
        Assert.Equal("language", (string?)chain["type"]);
        Assert.Equal(32768, (int?)chain["context_window"]);
        Assert.Single(models, item => Id(item) == "aki/flux2_klein");
        Assert.Contains(models, item => Id(item) == "aki/qwen_image_edit" && (string?)item?["type"] == "image");
        Assert.Contains(models, item => Id(item) == "aki/router/llm");
        foreach (var (id, type) in new[] { ("whisper-1", "transcription"), ("gpt-image-1", "image"), ("tts-1", "speech"), ("veo-3", "video") })
            Assert.Contains(models, item => Id(item) == $"ai302/{id}" && (string?)item?["type"] == type);
    }

    [Theory]
    [InlineData("chainhub", "/v1/chat/completions", "/v1/chat/completions")]
    [InlineData("chainhub", "/v1/responses", "/v1/responses")]
    [InlineData("chainhub", "/v1/messages", "/v1/messages")]
    [InlineData("aki", "/v1/chat/completions", "/openai/v1/chat/completions")]
    [InlineData("aki", "/v1/responses", "/openai/v1/chat/completions")]
    [InlineData("aki", "/v1/messages", "/anthropic/v1/messages")]
    [InlineData("ai302", "/v1/chat/completions", "/v1/chat/completions")]
    [InlineData("ai302", "/v1/responses", "/v1/responses")]
    [InlineData("ai302", "/v1/messages", "/v1/messages")]
    public async Task Text_uses_the_right_wire_and_preserves_native_fields(string provider, string route, string upstreamPath)
    {
        var (hostName, key) = provider switch { "aki" => ("aki.io", Aki), "ai302" => ("api.302.ai", AI302), _ => ("api.chainhub.tech", ChainHub) };
        await using var host = await Start(request =>
        {
            Assert.Equal((hostName, upstreamPath), (request.Host, request.Path));
            Assert.Equal($"Bearer {key.Item2}", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(key.Item1));
            var body = request.Body!;
            Assert.Equal("publisher/model", (string?)body["model"]);
            Assert.Equal("[null,false,0]", body["custom_sampler"]!["values"]!.ToJsonString());
            Assert.Null(body[provider]);
            Assert.Null(body["authorization"]);
            Assert.NotEqual(true, (bool?)body["stream"]);
            if (route.EndsWith("messages", StringComparison.Ordinal)) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request with { Path = upstreamPath.Replace("/openai", "").Replace("/anthropic", "") });
        });
        var payload = new JsonObject { ["model"] = $"{provider}/publisher/model", [provider] = JsonNode.Parse("""
            {"custom_sampler":{"values":[null,false,0]},"model":"override","stream":true,"authorization":"override"}
            """) };
        if (route == "/v1/responses") payload["input"] = "hello";
        else payload["messages"] = JsonNode.Parse("""[{"role":"user","content":"hello"}]""");
        if (route == "/v1/messages") payload["max_tokens"] = 32;
        using var response = await host.PostAsync(route, payload.ToJsonString(), key);
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData("chainhub")]
    [InlineData("ai302")]
    public async Task Vercel_chat_forwards_scoped_metadata_and_keeps_upstream_diagnostics(string provider)
    {
        var key = provider == "chainhub" ? ChainHub : AI302;
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.True(request.Stream);
            Assert.Equal(3, (int?)request.Body!["native_options"]!["budget"]);
            Assert.Equal("publisher/model", (string?)request.Body["model"]);
            return FixtureHost.Sse(
                """{"id":"chat-1","object":"chat.completion.chunk","model":"publisher/model","choices":[{"index":0,"delta":{"role":"assistant","content":"hello","native_delta":{"score":4}},"finish_reason":null}]}""",
                """{"id":"chat-1","object":"chat.completion.chunk","model":"publisher/model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"native_trace":{"value":42}}""",
                "[DONE]");
        });
        using var response = await host.PostAsync("/api/chat", $$$$"""
            {"model":"{{{{provider}}}}/publisher/model","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "providerMetadata":{"{{{{provider}}}}":{"native_options":{"budget":3},"model":"override"}}}
            """, key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_trace", wire);
    }

    [Fact]
    public async Task Aki_image_edit_uses_native_input_and_returns_completed_event_with_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("aki.io", "/api/call/qwen_image_edit"), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-aki", request.Headers["Authorization"]);
            Assert.Equal("fixture-aki", (string?)request.Body!["key"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["image"]);
            Assert.Equal(512, (int?)request.Body["width"]);
            Assert.Equal("[null,false]", request.Body["custom"]!.ToJsonString());
            return FixtureHost.Json("""{"success":true,"images":["png;base64,AQID"],"seed":7,"custom_response":{"units":5},"key":"fixture-aki"}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"aki/qwen_image_edit","prompt":"paint","images":[{"image_url":"data:image/png;base64,AQID"}],"size":"512x768","stream":true,
             "aki":{"key":"override","custom":[null,false]}}
            """, Aki);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("custom_response", wire);
        Assert.DoesNotContain("fixture-aki", wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AI302_transcription_passes_multipart_options_and_supports_completed_streaming(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.302.ai", "/302/v1/audio/transcriptions"), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-302", request.Headers["Authorization"]);
            Assert.Contains("timestamp_granularities[]", request.RawBody);
            Assert.Contains("segment", request.RawBody);
            Assert.Contains("whisper-1", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            return FixtureHost.Json("""{"text":"hello","duration":1.5,"diagnostics":{"frames":7}}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("ai302/whisper-1"), "model");
        form.Add(new StringContent("""{"timestamp_granularities":["segment"]}"""), "ai302");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "input.wav");
        if (stream) form.Add(new StringContent("true"), "stream");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, AI302);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(stream ? "transcript.text.done" : "diagnostics", wire);
    }

    [Fact]
    public async Task AI302_image_speech_and_video_deliver_assets_without_credentials()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example.test")
            {
                Assert.Empty(request.Headers);
                var mime = request.Path.Split('?')[0] switch { "/pic.png" => "image/png", "/speech.mp3" => "audio/mpeg", _ => "video/mp4" };
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
            }
            Assert.Equal("api.302.ai", request.Host);
            Assert.Equal("Bearer fixture-302", request.Headers["Authorization"]);
            switch (request.Path)
            {
                case "/302/v2/image/generate":
                    Assert.Equal("gpt-image-1", (string?)request.Body!["model"]);
                    Assert.Equal(384, (int?)request.Body["height"]);
                    Assert.Equal("[null,5]", request.Body["custom"]!.ToJsonString());
                    return FixtureHost.Json("""{"image_urls":["https://assets.example.test/pic.png?sig=private"],"job":{"id":7}}""");
                case "/302/audio/speech":
                    Assert.Equal("alloy", (string?)request.Body!["voice"]);
                    Assert.Equal(0.8, (double?)request.Body["volume"]);
                    return FixtureHost.Json("""{"audio_url":"https://assets.example.test/speech.mp3?sig=private","native_usage":[1,2]}""");
                case "/302/v2/video/create":
                    Assert.Equal("veo-3", (string?)request.Body!["model"]);
                    Assert.Equal("24", (string?)request.Body["fps"]);
                    Assert.Equal("no blur", (string?)request.Body["negative_prompt"]);
                    return FixtureHost.Json("""{"task_id":"task-1","status":"waiting"}""");
                case "/302/v2/video/fetch/task-1" when Interlocked.Increment(ref polls) == 1:
                    return FixtureHost.Json("""{"status":"running","progress":45}""");
                case "/302/v2/video/fetch/task-1":
                    return FixtureHost.Json("""{"status":"success","raw_response":{"file":{"download_url":"https://assets.example.test/movie.mp4?sig=private"}},"cost":{"amount":0}}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"ai302/gpt-image-1","prompt":"draw","size":"512x384","ai302":{"custom":[null,5]}}
            """, AI302);
        var imageResult = await Body(image);
        Assert.Equal("AQID", (string?)imageResult["data"]![0]!["b64_json"]);
        Assert.Equal(7, (int?)imageResult["providerMetadata"]!["ai302"]!["job"]!["id"]);
        Assert.DoesNotContain("sig=private", imageResult.ToJsonString());

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"ai302/tts-1","text":"speak","providerOptions":{"ai302":{"voice":"alloy","volume":0.8}}}
            """, AI302);
        var speechResult = await Body(speech);
        Assert.Equal("AQID", (string?)speechResult["audio"]!["base64"]);
        Assert.Equal("[1,2]", speechResult["providerMetadata"]!["ai302"]!["native_usage"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", speechResult.ToJsonString());

        using var started = await host.PostAsync("/api/videos", """
            {"model":"ai302/veo-3","prompt":"render","fps":24,"providerOptions":{"ai302":{"negative_prompt":"no blur","model":"override"}}}
            """, AI302);
        var route = $"/api/videos/{(string?)(await Body(started))["operation"]}";
        using var pending = await host.GetAsync(route, AI302);
        Assert.Equal(45, (int?)(await Body(pending))["providerMetadata"]!["ai302"]!["progress"]);
        using var complete = await host.GetAsync(route, AI302);
        var video = await Body(complete);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.DoesNotContain("sig=private", video.ToJsonString());
    }

    private static string? Id(JsonNode? node) => (string?)node?["id"];
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), chainHubAkiAI302: true);
}
