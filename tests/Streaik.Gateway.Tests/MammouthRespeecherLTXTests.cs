using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class MammouthRespeecherLTXTests
{
    private static readonly (string, string) Mammouth = ("x-mammouth-key", "fixture");
    private static readonly (string, string) Respeecher = ("x-respeecher-key", "fixture");
    private static readonly (string, string) LTX = ("x-ltx-key", "fixture");

    [Fact]
    public async Task Models_use_the_native_catalogs_and_static_ltx_models()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "api.mammouth.ai")
            {
                Assert.Equal("/public/models", request.Path);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return FixtureHost.Json("""{"data":[{"id":"vendor/chat"},{"id":"vendor/chat"},{"id":"flux-2"},{"id":"bge-m3"},{"id":"whisper"}]}""");
            }
            Assert.Equal("api.respeecher.com", request.Host);
            Assert.Equal("fixture", request.Headers["X-API-Key"]);
            return request.Path switch
            {
                "/v1/public/tts/en-rt/voices" => FixtureHost.Json("""[{"id":"voice-1","full_name":"Demo"},{"id":"voice-1"}]"""),
                "/v1/public/tts/de-rt/voices" => FixtureHost.Json("{}", HttpStatusCode.NotFound),
                _ => FixtureHost.Json("[]")
            };
        }, mammouthRespeecherLtx: true);

        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("mammouth/", await GatewayTests.Success(unconfigured));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Mammouth, Respeecher, LTX);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Single(models, model => (string?)model?["id"] == "mammouth/vendor/chat" && (string?)model["type"] == "language");
        Assert.Contains(models, model => (string?)model?["id"] == "mammouth/bge-m3" && (string?)model["type"] == "embedding");
        Assert.Contains(models, model => (string?)model?["id"] == "mammouth/flux-2" && (string?)model["type"] == "image");
        Assert.DoesNotContain(models, model => (string?)model?["id"] == "mammouth/whisper");
        Assert.Single(models, model => (string?)model?["id"] == "respeecher/en-rt/voice-1" && (string?)model["type"] == "speech");
        Assert.Equal(3, models.Count(model => ((string?)model?["id"])?.StartsWith("ltx/", StringComparison.Ordinal) == true && (string?)model?["type"] == "video"));
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"Hello"}],"stream":true,"mammouth":{"future":{"value":12345678901234567890.123456789},"model":"wrong","stream":false}}""")]
    [InlineData("/v1/responses", """{"input":"Hello","mammouth":{"future":{"value":12345678901234567890.123456789},"model":"wrong"}}""")]
    [InlineData("/v1/messages", """{"messages":[{"role":"user","content":"Hello"}],"max_tokens":50,"mammouth":{"future":{"value":12345678901234567890.123456789},"model":"wrong"}}""")]
    [InlineData("/api/chat", """{"messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"Hello"}]}],"providerMetadata":{"mammouth":{"future":{"value":12345678901234567890.123456789},"model":"wrong"}}}""")]
    public async Task Mammouth_chat_uses_the_same_upstream_on_each_existing_surface(string path, string json)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.mammouth.ai", request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.Equal("12345678901234567890.123456789", request.Body["future"]!["value"]!.ToJsonString());
            Assert.Null(request.Body["mammouth"]);
            return FixtureHost.Reply(request);
        }, mammouthRespeecherLtx: true);
        var request = JsonNode.Parse(json)!.AsObject();
        request["model"] = "mammouth/vendor/chat";
        using var response = await host.PostAsync(path, request.ToJsonString(), Mammouth);
        var text = await GatewayTests.Success(response);
        Assert.Contains("hello", text);
        if (path == "/v1/chat/completions")
        {
            Assert.Contains("[DONE]", text);
            Assert.Contains("future_response", text);
            Assert.True(Assert.Single(host.Requests).Stream);
        }
    }

    [Fact]
    public async Task Mammouth_images_and_embeddings_keep_raw_extensions()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.True((bool?)request.Body!["future"]!["flag"]);
            Assert.Null(request.Body["authorization"]);
            if (request.Path == "/v1/embeddings")
            {
                Assert.Equal("bge-m3", (string?)request.Body["model"]);
                Assert.Equal("hello", (string?)request.Body["input"]![0]);
                var reply = FixtureHost.Json("""{"object":"list","model":"bge-m3","data":[{"index":0,"object":"embedding","embedding":[0.25]}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"build":42}}""");
                reply.Headers.Add("x-request-id", "embedding-request");
                reply.Headers.Add("Set-Cookie", "private-cookie");
                return reply;
            }
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("flux-2", (string?)request.Body["model"]);
            Assert.Equal("A tree", (string?)request.Body["messages"]![0]!["content"]);
            Assert.False((bool?)request.Body["stream"]);
            Assert.Null(request.Body["prompt"]);
            return FixtureHost.Json("""
                {"created":1,"usage":{"prompt_tokens":2,"completion_tokens":4,"total_tokens":6},"trace":{"build":42},
                 "choices":[{"message":{"images":[{"image_url":{"url":"data:image/png;base64,AQID","score":0.8}}]}}]}
                """);
        }, mammouthRespeecherLtx: true);
        using var image = await host.PostAsync("/api/images", """
            {"model":"mammouth/flux-2","prompt":"A tree","providerOptions":{"mammouth":{"future":{"flag":true},"authorization":"not-a-key","messages":[],"stream":true}}}
            """, Mammouth);
        var output = await Body(image);
        Assert.Equal("data:image/png;base64,AQID", (string?)output["images"]?[0]);
        Assert.Equal(42, (int?)output["providerMetadata"]?["mammouth"]?["trace"]?["build"]);
        Assert.Equal(0.8, (double?)output["providerMetadata"]?["mammouth"]?["choices"]?[0]?["message"]?["images"]?[0]?["image_url"]?["score"]);
        Assert.Equal(6, (int?)output["usage"]?["totalTokens"]);

        using var nativeImage = await host.PostAsync("/v1/images/generations", """
            {"model":"mammouth/flux-2","prompt":"A tree","response_format":"url","mammouth":{"future":{"flag":true}}}
            """, Mammouth);
        Assert.Equal("data:image/png;base64,AQID", (string?)(await Body(nativeImage))["data"]?[0]?["url"]);

        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"mammouth/bge-m3","values":["hello"],"providerOptions":{"mammouth":{"future":{"flag":true},"authorization":"not-a-key","input":["wrong"]}}}
            """, Mammouth);
        var vectors = await Body(embedding);
        Assert.Equal(0.25, (double?)vectors["embeddings"]?[0]?[0]);
        Assert.Equal(42, (int?)vectors["response"]?["body"]?["trace"]?["build"]);
        var requestId = Assert.Single(vectors["response"]!["headers"]!.AsObject(), pair => pair.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("embedding-request", (string?)requestId.Value);
        Assert.DoesNotContain("private-cookie", vectors.ToJsonString());
    }

    [Fact]
    public async Task Respeecher_returns_wav_and_parses_ndjson_streams_without_losing_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("fixture", request.Headers["X-API-Key"]);
            Assert.Equal("voice-1", (string?)request.Body!["voice"]!["id"]);
            Assert.Equal("hello", (string?)request.Body["transcript"]);
            Assert.Equal(7, (int?)request.Body["sampling_params"]?["future"]?[0]);
            Assert.Null(request.Body["providerOptions"]);
            if (request.Path.EndsWith("/bytes", StringComparison.Ordinal)) return Binary("audio/wav");
            Assert.Equal("/v1/public/tts/en-rt/tts/sse", request.Path);
            Assert.Equal("pcm_s16le", (string?)request.Body["output_format"]?["encoding"]);
            Assert.Equal(24000, (int?)request.Body["output_format"]?["sample_rate"]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"type":"chunk","data":"AQID","diagnostic":{"value":12345678901234567890.123456789}}
                    {"type":"chunk","data":"BAUG"}
                    """, Encoding.UTF8, "application/x-ndjson")
            };
        }, mammouthRespeecherLtx: true);
        using var bytes = await host.PostAsync("/v1/audio/speech", """
            {"model":"respeecher/en-rt/voice-1","input":"hello","response_format":"wav","providerOptions":{"respeecher":{"voice":{"id":"wrong","style":"calm"},"transcript":"wrong","sampling_params":{"future":[7]}}}}
            """, Respeecher);
        Assert.True(bytes.IsSuccessStatusCode, await bytes.Content.ReadAsStringAsync());
        Assert.Equal("audio/wav", bytes.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await bytes.Content.ReadAsByteArrayAsync());

        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"respeecher/en-rt/voice-1","input":"hello","response_format":"pcm","stream_format":"sse","sampling_params":{"future":[7]}}
            """, Respeecher);
        var native = await GatewayTests.Success(sse);
        Assert.Contains("speech.audio.delta", native);
        Assert.Contains("speech.audio.done", native);

        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"respeecher/en-rt/voice-1","text":[{"text":"hel"},{"text":"lo"}],"includeRawChunks":true,
             "providerOptions":{"respeecher":{"sampling_params":{"future":[7]},"output_format":{"sample_rate":8000}}}}
            """, Respeecher);
        var speech = await GatewayTests.Success(stream);
        Assert.Contains("\"type\":\"raw\"", speech);
        Assert.Contains("\"type\":\"finish\"", speech);
        Assert.Contains("12345678901234567890.123456789", speech);
        Assert.Contains("\"providerMetadata\":{\"respeecher\":", speech);
    }

    [Theory]
    [InlineData("text-to-video", """{"prompt":"A tree","resolution":"1920x1080","duration":6,"generateAudio":true}""", "{}", "prompt", "A tree")]
    [InlineData("image-to-video", """{"prompt":"A tree","resolution":"1920x1080","duration":6,"image":{"type":"file","mediaType":"image/png","data":"AQID"}}""", """{"last_frame_data":"BAUG"}""", "last_frame_uri", "data:image/png;base64,BAUG")]
    [InlineData("audio-to-video", """{"prompt":"A tree"}""", """{"audio_data":"AQID"}""", "audio_uri", "data:audio/wav;base64,AQID")]
    [InlineData("retake", "{}", """{"duration":1.25,"start_time":0.5,"video_data":"AQID","mode":"replace_audio"}""", "mode", "replace_audio")]
    [InlineData("extend", "{}", """{"duration":1.25,"video_data":"AQID","mode":"end"}""", "mode", "end")]
    [InlineData("video-to-video-hdr", "{}", """{"video_data":"AQID"}""", "video_uri", "data:video/mp4;base64,AQID")]
    public async Task LTX_maps_all_six_operations_and_forwards_only_selected_native_options(string operation, string input, string options, string field, string expected)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.ltx.io", request.Host);
            Assert.Equal($"/v2/{operation}", request.Path);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.Equal(expected, (string?)request.Body![field]);
            Assert.Equal("12345678901234567890.123456789", request.Body["future"]!["value"]!.ToJsonString());
            Assert.Null(request.Body["operation"]);
            Assert.Null(request.Body["video_data"]);
            Assert.Null(request.Body["preferred_result_key"]);
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body["other"]);
            if (operation is "retake" or "extend") Assert.Equal(1.25, (double?)request.Body["duration"]);
            if (operation == "video-to-video-hdr") Assert.Null(request.Body["model"]);
            return FixtureHost.Json("""{"id":"job-42","trace":{"version":2}}""", HttpStatusCode.Accepted);
        }, configure: services => services.AddStreaikReferences(), mammouthRespeecherLtx: true);
        var native = JsonNode.Parse(options)!.AsObject();
        native["operation"] = operation;
        native["preferred_result_key"] = "exr_frames_url";
        native["authorization"] = "not-a-key";
        native["future"] = JsonNode.Parse("""{"value":12345678901234567890.123456789}""");
        var request = JsonNode.Parse(input)!.AsObject();
        request["model"] = operation == "video-to-video-hdr" ? "ltx/video-to-video-hdr" : "ltx/ltx-2-3-fast";
        request["providerOptions"] = new JsonObject { ["ltx"] = native, ["other"] = new JsonObject { ["ignored"] = true } };
        using var response = await host.PostAsync("/api/videos", request.ToJsonString(), LTX);
        var body = await Body(response);
        Assert.StartsWith("ltx/", (string?)body["operation"]);
        Assert.DoesNotContain("job-42", (string?)body["operation"]);
        Assert.Equal(2, (int?)body["providerMetadata"]?["ltx"]?["submit"]?["trace"]?["version"]);
    }

    [Fact]
    public async Task LTX_polls_the_original_endpoint_and_uses_unauthenticated_delivery()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "assets.ltx.test")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("x-ltx-key"));
                Assert.StartsWith("/frames.zip", request.Path);
                return Binary("application/zip");
            }
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            if (request.Path == "/v2/video-to-video-hdr") return FixtureHost.Json("""{"id":"conversion"}""", HttpStatusCode.Accepted);
            Assert.Equal("/v2/video-to-video-hdr/conversion", request.Path);
            return FixtureHost.Json(Interlocked.Increment(ref polls) switch
            {
                1 => """{"status":"processing","progress":0.5}""",
                2 => """{"status":"completed","result":{"video_url":"https://assets.ltx.test/unused.mp4","exr_frames_url":"https://assets.ltx.test/frames.zip?signature=private"},"trace":{"build":42}}""",
                _ => """{"status":"failed","error":{"message":"render failed"},"trace":{"build":43}}"""
            });
        }, configure: services => services.AddStreaikReferences(), mammouthRespeecherLtx: true);
        using var start = await host.PostAsync("/api/videos", """
            {"model":"ltx/video-to-video-hdr","providerOptions":{"ltx":{"video_data":"AQID","preferred_result_key":"exr_frames_url"}}}
            """, LTX);
        var operation = (string?)(await Body(start))["operation"];
        using var pending = await host.GetAsync($"/api/videos/{operation}", LTX);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var complete = await host.GetAsync($"/api/videos/{operation}", LTX);
        var video = await Body(complete);
        Assert.Equal("completed", (string?)video["status"]);
        Assert.Equal("application/zip", (string?)video["videos"]?[0]?["mediaType"]);
        Assert.Equal("AQID", (string?)video["videos"]?[0]?["data"]);
        Assert.Equal(42, (int?)video["providerMetadata"]?["ltx"]?["job"]?["trace"]?["build"]);
        Assert.DoesNotContain("signature=private", video.ToJsonString());
        using var failed = await host.GetAsync($"/api/videos/{operation}", LTX);
        var error = await Body(failed);
        Assert.Equal("error", (string?)error["status"]);
        Assert.Contains("render failed", (string?)error["error"]);
    }

    [Fact]
    public async Task LTX_uses_existing_vercel_video_chat_adapter_for_promptless_hdr()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v2/video-to-video-hdr" when (string?)request.Body?["video_uri"] == "data:video/mp4;base64,AQID"
                => FixtureHost.Json("""{"id":"conversion"}""", HttpStatusCode.Accepted),
            "/v2/video-to-video-hdr/conversion" => FixtureHost.Json("""
                {"status":"completed","result":{"video_url":"https://assets.ltx.test/video.mp4"},"trace":{"build":42}}
                """),
            "/video.mp4" when request.Host == "assets.ltx.test" => Binary("video/mp4"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Path}")
        }, configure: services => services.AddStreaikReferences(), mammouthRespeecherLtx: true);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"ltx/video-to-video-hdr","messages":[{"id":"1","role":"user","parts":[
                {"type":"file","url":"data:video/mp4;base64,AQID","mediaType":"video/mp4"}
            ]}]}
            """, LTX);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("generate_video", stream);
        Assert.Contains("\"status\":\"completed\"", stream);
        Assert.Contains("\"build\":42", stream);
    }

    [Theory]
    [InlineData("""{"model":"ltx/ltx-2-3-fast","prompt":"A tree","duration":6.5,"resolution":"1920x1080"}""")]
    [InlineData("""{"model":"ltx/video-to-video-hdr","providerOptions":{"ltx":{"video_uri":"https://assets.ltx.test/movie.mp4"}}}""")]
    [InlineData("""{"model":"ltx/ltx-2-3-fast","providerOptions":{"ltx":{"operation":"../other"}}}""")]
    public async Task LTX_rejects_invalid_jobs_before_contacting_the_provider(string input)
    {
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddStreaikReferences(), mammouthRespeecherLtx: true);
        using var response = await host.PostAsync("/api/videos", input, LTX);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string mime)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        message.Content.Headers.ContentType = new(mime);
        return message;
    }
}
