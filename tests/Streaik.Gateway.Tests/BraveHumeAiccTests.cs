using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class BraveHumeAiccTests
{
    private static readonly (string, string) Brave = ("X-Brave-Key", "fixture-brave");
    private static readonly (string, string) Hume = ("X-HumeAI-Key", "fixture-hume");
    private static readonly (string, string) Aicc = ("X-AICC-Key", "fixture-aicc");

    [Fact]
    public async Task Lists_Brave_models_paginated_Hume_voices_and_Aicc_media_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v0/tts/voices?provider=HUME_AI&page_number=0&page_size=100" => Voices("public-1", 2),
            "/v0/tts/voices?provider=HUME_AI&page_number=1&page_size=100" => Voices("public-2", 2),
            "/v0/tts/voices?provider=CUSTOM_VOICE&page_number=0&page_size=100" => Voices("private-1", 1),
            "/v1/models" => FixtureHost.Json("""[{"id":"vendor/claude","context_length":8000},{"id":"gemini-3-pro-image-preview"},{"id":"vendor/veo-3"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Brave, Hume, Aicc);
        var items = (await Body(response))["data"]!.AsArray();
        Assert.Equal("language", Type("brave/brave-pro"));
        Assert.Equal("speech", Type("humeai/octave/HUME_AI/public-2"));
        Assert.Equal("speech", Type("humeai/octave/CUSTOM_VOICE/private-1"));
        Assert.Equal("image", Type("aicc/gemini-3-pro-image-preview"));
        Assert.Equal("video", Type("aicc/vendor/veo-3"));
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests.Where(request => request.Host == "api.hume.ai"), request => Assert.Equal("fixture-hume", request.Headers["X-Hume-Api-Key"]));

        string? Type(string id) => (string?)Assert.Single(items, item => (string?)item?["id"] == id)!["type"];
        static HttpResponseMessage Voices(string id, int pages)
            => FixtureHost.Json($$"""{"voices_page":[{"id":"{{id}}"}],"total_pages":{{pages}}}""");
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"brave/brave","messages":[{"role":"user","content":"earlier"},{"role":"user","content":"latest"}],"brave":{"native":[null,false,0]}}""")]
    [InlineData("/v1/messages", """{"model":"brave/brave","max_tokens":30,"messages":[{"role":"user","content":"latest"}],"brave":{"native":[null,false,0]}}""")]
    [InlineData("/v1/responses", """{"model":"brave/brave","input":"latest","brave":{"native":[null,false,0]}}""")]
    public async Task Brave_bridges_text_surfaces_with_the_last_user_message_and_native_options(string route, string payload)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.search.brave.com", "/res/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("fixture-brave", request.Headers["x-subscription-token"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("brave", (string?)request.Body!["model"]);
            var user = Assert.Single(request.Body["messages"]!.AsArray());
            Assert.Contains("latest", user!.ToJsonString());
            Assert.Equal("[null,false,0]", request.Body["native"]!.ToJsonString());
            return FixtureHost.Reply(request with { Path = "/v1/chat/completions" });
        });
        using var response = await host.PostAsync(route, payload, Brave, Hume);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"brave/brave-pro","stream":true,"messages":[{"role":"user","content":"latest"}]}""", "brave_events")]
    [InlineData("/api/chat", """{"model":"brave/brave-pro","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"latest"}]}]}""", "source-url")]
    public async Task Brave_handles_tag_boundaries_and_preserves_search_metadata(string route, string payload, string expected)
    {
        await using var host = await Start(request =>
        {
            Assert.True(request.Stream);
            return FixtureHost.Sse(
                """{"id":"chat_1","model":"brave-pro","choices":[{"index":0,"delta":{"content":"Answer <cita"}}]}""",
                """{"id":"chat_1","model":"brave-pro","choices":[{"index":0,"delta":{"content":"tion>{\"url\":\"https://example.com/article\",\"title\":\"Article\",\"native\":[null,false]}</citation><usage>{\"X-Request-Total-Cost\":\"0.04\"}</usage>"}}]}""",
                """{"id":"chat_1","model":"brave-pro","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}""",
                "[DONE]");
        });
        using var response = await host.PostAsync(route, payload, Brave);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(expected, wire);
        Assert.Contains("Answer", wire);
        Assert.Contains("https://example.com/article", wire);
        Assert.DoesNotContain("<citation>", wire);
        if (route.StartsWith("/v1/", StringComparison.Ordinal)) Assert.Contains("\"cost\":0.04", wire);
    }

    [Fact]
    public async Task Brave_research_and_entity_images_use_existing_Vercel_parts()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example")
            {
                Assert.False(request.Headers.ContainsKey("x-subscription-token"));
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3])
                    { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
            }
            return FixtureHost.Sse(
                """{"id":"chat_1","model":"brave-pro","choices":[{"index":0,"delta":{"content":"<queries>[\"paint\"]</queries><thinking>{\"urls_selected\":[\"https://example.com/ref\"]}</thinking>"}}]}""",
                """{"id":"chat_1","model":"brave-pro","choices":[{"index":0,"delta":{"content":"<enum_item>{\"name\":\"Paint\",\"href\":\"https://example.com/paint\",\"original_tokens\":\"Paint\",\"images\":[\"https://assets.example/paint.png\"]}</enum_item>"},"finish_reason":"stop"}]}""",
                "[DONE]");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"brave/brave-pro","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"search"}]}]}
            """, Brave);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("https://example.com/ref", wire);
        Assert.Contains("data:image/png;base64,AQID", wire);
        Assert.Contains("entity_image", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Hume_buffered_speech_preserves_generation_metadata_and_native_context()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.hume.ai", "/v0/tts"), (request.Host, request.Path));
            Assert.Equal("fixture-hume", request.Headers["X-Hume-Api-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            var utterance = request.Body!["utterances"]![0]!;
            Assert.Equal("voice-abc", (string?)utterance["voice"]!["id"]);
            Assert.Equal("CUSTOM_VOICE", (string?)utterance["voice"]!["provider"]);
            Assert.Equal("A calm tone", (string?)utterance["description"]);
            Assert.Equal("prior", (string?)request.Body["context"]!["generation_id"]);
            Assert.Equal("[null,false,0]", request.Body["future"]!.ToJsonString());
            return FixtureHost.Json("""{"request_id":"req-1","generations":[{"audio":"AQID","generation_id":"gen-1","future":[null,false,0]}]}""");
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"humeai/octave/CUSTOM_VOICE/voice-abc","text":"hello","instructions":"A calm tone","outputFormat":"wav",
             "providerOptions":{"humeai":{"context_generation_id":"prior","future":[null,false,0]}}}
            """, Hume, Aicc);
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        var metadata = body["providerMetadata"]!["humeai"]!;
        Assert.Equal("req-1", (string?)metadata["request_id"]);
        Assert.Equal("[null,false,0]", metadata["generations"]![0]!["future"]!.ToJsonString());
        Assert.Null(metadata["generations"]![0]!["audio"]);
    }

    [Theory]
    [InlineData("/v1/audio/speech", """{"model":"humeai/octave","input":"hello","voice":"id-voice","stream_format":"sse"}""", "speech.audio.delta")]
    [InlineData("/api/speech/stream", """{"model":"humeai/octave","text":[{"text":"hello","voice":"id-voice"}],"includeRawChunks":true}""", "future_timestamp")]
    public async Task Hume_streams_audio_on_the_existing_audio_routes(string route, string body, string marker)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v0/tts/stream/json", request.Path);
            Assert.Equal("hello", (string?)request.Body!["utterances"]![0]!["text"]);
            Assert.Equal("id-voice", (string?)request.Body["utterances"]![0]!["voice"]!["id"]);
            return FixtureHost.Sse("""{"type":"audio","audio":"AQID","request_id":"r"}""",
                """{"type":"timestamp","future_timestamp":[false,0,null]}""", "[DONE]");
        });
        using var response = await host.PostAsync(route, body, Hume);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains(marker, wire);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"aicc/vendor/Model","messages":[{"role":"user","content":"hello"}],"aicc":{"future":[null,false,0]}}""")]
    [InlineData("/v1/responses", """{"model":"aicc/vendor/Model","input":"hello","stream":true,"aicc":{"future":[null,false,0]}}""")]
    [InlineData("/v1/messages", """{"model":"aicc/vendor/Model","max_tokens":30,"messages":[{"role":"user","content":"hello"}],"aicc":{"future":[null,false,0]}}""")]
    public async Task Aicc_uses_native_text_endpoints_without_losing_extensions(string route, string payload)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.ai.cc", route), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-aicc", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Hume.Item1));
            Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
            Assert.Equal("[null,false,0]", request.Body["future"]!.ToJsonString());
            if (route == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync(route, payload, Aicc, Hume);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
    }

    [Fact]
    public async Task Aicc_Gemini_uses_native_image_shape_and_preserves_non_media_fields()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1beta/models/gemini-3-pro-image-preview:generateContent", request.Path);
            Assert.Equal("paint", (string?)request.Body!["contents"]![0]!["parts"]![0]!["text"]);
            Assert.Equal("16:9", (string?)request.Body["generationConfig"]!["imageConfig"]!["aspectRatio"]);
            Assert.Equal("[null,false,0]", request.Body["generationConfig"]!["future"]!.ToJsonString());
            return FixtureHost.Json("""
                {"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/webp","data":"AQID","details":[null,false,0]}}]}}],"usageMetadata":{"promptTokenCount":8}}
                """);
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"aicc/gemini-3-pro-image-preview","prompt":"paint","aicc":{"aspectRatio":"16:9","generationConfig":{"future":[null,false,0]}}}
            """, Aicc);
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.Equal("webp", (string?)body["output_format"]);
        var native = body["providerMetadata"]!["aicc"]!["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!;
        Assert.Equal("[null,false,0]", native["details"]!.ToJsonString());
        Assert.Null(native["data"]);
    }

    [Fact]
    public async Task Aicc_streams_OpenAI_image_edits_with_native_events()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/images/edits", request.Path);
            Assert.True(request.Stream);
            Assert.Contains("name=image", request.RawBody);
            Assert.Contains("name=partial_images", request.RawBody);
            return FixtureHost.Sse("""{"type":"image_edit.partial_image","b64_json":"AQ==","partial_image_index":0,"future_partial":true}""",
                """{"type":"image_edit.completed","b64_json":"AQID","future_done":[null,false,0]}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"aicc/gpt-image-1","prompt":"paint","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true,"partial_images":1}
            """, Aicc);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("future_partial", wire);
        Assert.Contains("future_done", wire);
    }

    [Fact]
    public async Task Aicc_video_jobs_preserve_create_pending_and_completed_metadata()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-aicc", request.Headers["Authorization"]);
            return request.Path switch
            {
                "/v1/video/generations" => Create(request.Body!),
                "/v1/video/generations/task_1" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"status":"running","progress":10}"""),
                "/v1/video/generations/task_1" => FixtureHost.Json("""{"status":"succeeded","raw":[null,false,0]}"""),
                "/v1/videos/task_1/content" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3])
                    { Headers = { ContentType = new MediaTypeHeaderValue("video/mp4") } } },
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var started = await host.PostAsync("/api/videos", """
            {"model":"aicc/veo-3","prompt":"render","resolution":"1280x720","duration":5,"providerOptions":{"aicc":{"parameters":{"watermark":false},"native":[null,false,0]}}}
            """, Aicc);
        var job = await Body(started);
        Assert.Equal("pending", (string?)job["providerMetadata"]!["aicc"]!["status"]);
        var route = $"/api/videos/{(string?)job["operation"]}";
        using var pending = await host.GetAsync(route, Aicc);
        Assert.Equal(10, (int?)(await Body(pending))["providerMetadata"]!["aicc"]!["progress"]);
        using var completed = await host.GetAsync(route, Aicc);
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("[null,false,0]", result["providerMetadata"]!["aicc"]!["raw"]!.ToJsonString());

        static HttpResponseMessage Create(JsonNode body)
        {
            Assert.Equal("render", (string?)body["input"]!["prompt"]);
            Assert.Equal("1280*720", (string?)body["parameters"]!["size"]);
            Assert.Equal(5, (int?)body["parameters"]!["duration"]);
            Assert.False((bool?)body["parameters"]!["watermark"]);
            Assert.Equal("[null,false,0]", body["native"]!.ToJsonString());
            return FixtureHost.Json("""{"id":"task_1","status":"pending"}""");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), braveHumeAicc: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
