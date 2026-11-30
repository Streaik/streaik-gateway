using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class DeepbricksRegoloHedraTests
{
    [Fact]
    public async Task Models_use_the_legacy_static_and_native_catalogs()
    {
        await using var host = await FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            ("api.regolo.ai", "/models") => FixtureHost.Json("""[{"id":"chat"},{"id":"faster-whisper-large-v3"}]"""),
            ("api.hedra.com", "/v3/models") => HedraCatalog(request),
            _ => FixtureHost.Reply(request)
        }, deepbricksRegoloHedra: true);
        using var response = await host.GetAsync("/v1/models", ("x-deepbricks-key", "fixture"), ("x-regoloai-key", "fixture"), ("x-hedra-key", "fixture"));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, model => (string?)model?["id"] == "deepbricks/GPT-5.1");
        Assert.Contains(models, model => (string?)model?["id"] == "regoloai/chat");
        var whisper = Assert.Single(models, model => (string?)model?["id"] == "regoloai/faster-whisper-large-v3");
        Assert.Equal("transcription", (string?)whisper!["type"]);
        Assert.Contains(models, model => (string?)model?["id"] == "hedra/voice" && (string?)model["type"] == "speech");
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.deepbricks.ai");
    }

    [Fact]
    public async Task Deepbricks_stream_preserves_unknown_fields_without_overriding_controls()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.deepbricks.ai", request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.Equal("GPT-5.1", (string?)request.Body!["model"]);
            Assert.True((bool?)request.Body["stream"]);
            Assert.Equal(2, (int?)request.Body["future_option"]?["level"]);
            Assert.Null(request.Body["deepbricks"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Sse("""
                {"id":"fixture","object":"chat.completion.chunk","model":"GPT-5.1","created":1,"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"future_chunk":{"version":2}}
                """, "[DONE]");
        }, deepbricksRegoloHedra: true);
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"deepbricks/GPT-5.1","messages":[{"role":"user","content":"Hi"}],"stream":true,
             "deepbricks":{"future_option":{"level":2},"model":"other","stream":false,"authorization":"other"}}
            """, ("x-deepbricks-key", "fixture"));
        var stream = await GatewayTests.Success(response);
        Assert.Contains("future_chunk", stream);
        Assert.Contains("[DONE]", stream);
    }

    [Fact]
    public async Task Deepbricks_responses_bridge_forwards_scoped_options()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("strict", (string?)request.Body!["custom_sampler"]?["mode"]);
            return FixtureHost.Reply(request);
        }, deepbricksRegoloHedra: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"deepbricks/GPT-5.1","input":"Hi","deepbricks":{"custom_sampler":{"mode":"strict"}}}
            """, ("x-deepbricks-key", "fixture"));
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Regolo_rerank_tags_input_and_preserves_response_diagnostics()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.regolo.ai", request.Host);
            Assert.Equal("/rerank", request.Path);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.EndsWith("\n<Query>: example", (string?)request.Body!["query"]);
            Assert.Equal("<Document>: first", (string?)request.Body["documents"]![0]);
            Assert.Equal("<Document>: second", (string?)request.Body["documents"]![1]);
            Assert.Equal(1, (int?)request.Body["top_n"]);
            Assert.True((bool?)request.Body["native"]?["flag"]);
            return FixtureHost.Json("""{"results":[{"index":0,"relevance_score":0.1},{"index":1,"relevance_score":0.9}],"trace":{"build":42}}""");
        }, deepbricksRegoloHedra: true);
        using var response = await host.PostAsync("/api/rerank", """
            {"model":"regoloai/Qwen3-Reranker-4B","query":"example","documents":{"type":"text","values":["first","<Document>: second"]},
             "topN":1,"providerOptions":{"regoloai":{"native":{"flag":true},"TOP_N":9}}}
            """, ("x-regoloai-key", "fixture"));
        var result = await Body(response);
        Assert.Equal(1, (int?)Assert.Single(result["ranking"]!.AsArray())!["index"]);
        Assert.Equal(42, (int?)result["providerMetadata"]?["regoloai"]?["trace"]?["build"]);
    }

    [Fact]
    public async Task Regolo_embeddings_and_images_keep_nested_native_options_and_diagnostics()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.True((bool?)request.Body!["native"]?["flag"]);
            return request.Path switch
            {
                "/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"embed","data":[{"object":"embedding","index":0,"embedding":[0.1]}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"build":42}}"""),
                "/v1/images/generations" => FixtureHost.Json("""{"data":[{"b64_json":"AQID","seed":99}],"trace":{"build":42}}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        }, deepbricksRegoloHedra: true);
        var key = ("x-regoloai-key", "fixture");
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"regoloai/embed","values":["test"],"providerOptions":{"regoloai":{"native":{"flag":true}}}}
            """, key);
        var embedded = await GatewayTests.Success(embedding);
        Assert.Contains("trace", embedded);
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"regoloai/Qwen-Image","prompt":"A tree","stream":true,"regoloai":{"native":{"flag":true}}}
            """, key);
        var stream = await GatewayTests.Success(image);
        Assert.Contains("image_generation.completed", stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("trace", stream);
    }

    [Fact]
    public async Task Regolo_native_transcription_emits_final_frames_from_multipart_batch()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("faster-whisper-large-v3", request.RawBody);
            Assert.Contains("audio.wav", request.RawBody);
            Assert.Contains("native_mode", request.RawBody);
            Assert.DoesNotContain("redirect", request.RawBody);
            return FixtureHost.Json("""{"text":"hello","language":"en","trace":{"build":42}}""");
        }, deepbricksRegoloHedra: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("regoloai/faster-whisper-large-v3"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"native_mode":{"level":1},"model":"redirect"}"""), "regoloai");
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "audio.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, ("x-regoloai-key", "fixture"));
        var stream = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.delta", stream);
        Assert.Contains("transcript.text.done", stream);
        Assert.Contains("hello", stream);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "/v3/chat/completions", """{"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/v1/responses", "/v3/responses", """{"input":"hi"}""")]
    [InlineData("/v1/messages", "/v3/anthropic/v1/messages", """{"messages":[{"role":"user","content":"hi"}],"max_tokens":128}""")]
    public async Task Hedra_text_uses_native_bearer_endpoints(string route, string upstreamRoute, string json)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v3/models") return HedraCatalog(request);
            return FixtureHost.Reply(request with { Path = route });
        }, deepbricksRegoloHedra: true);
        var input = JsonNode.Parse(json)!.AsObject();
        input["model"] = "hedra/text";
        input["hedra"] = JsonNode.Parse("""{"native_diagnostics":{"level":42}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), ("x-hedra-key", "fixture"));
        var request = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstreamRoute, request.Path);
        Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
        Assert.Equal("text", (string?)request.Body!["model"]);
        Assert.Equal(42, (int?)request.Body["native_diagnostics"]?["level"]);
        if (route == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Hedra_video_jobs_keep_metadata_and_download_without_credentials()
    {
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "cdn.hedra.test")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Binary("video/mp4");
            }
            Assert.Equal("Key fixture", request.Headers["Authorization"]);
            if (request.Path == "/v3/models/movie")
            {
                var input = request.Body!["input"]!;
                Assert.Equal("A tree", (string?)input["prompt"]);
                Assert.Equal(3000, (int?)input["duration_ms"]);
                Assert.True((bool?)input["native"]?["flag"]);
                Assert.Null(input["authorization"]);
                return FixtureHost.Json("""{"job_id":"job1","trace":{"build":1}}""");
            }
            Assert.Equal("/v3/jobs/job1", request.Path);
            return FixtureHost.Json(++calls switch { 1 => """{"status":"IN_PROGRESS"}""", 2 => """
                {"status":"COMPLETED","outputs":[{"url":"https://cdn.hedra.test/asset?signature=private","content_type":"video/mp4","width":640}],"trace":{"build":42}}
                """, _ => """{"status":"FAILED","error":{"message":"render failed"},"trace":{"build":43}}""" });
        }, configure: services => services.AddStreaikReferences(), deepbricksRegoloHedra: true);
        var key = ("x-hedra-key", "fixture");
        using var start = await host.PostAsync("/api/videos", """
            {"model":"hedra/movie","prompt":"A tree","duration":3,"providerOptions":{"hedra":{"input":{"native":{"flag":true},"authorization":"not allowed"}}}}
            """, key);
        var submitted = await Body(start);
        var operation = (string?)submitted["operation"];
        Assert.Equal(1, (int?)submitted["providerMetadata"]?["hedra"]?["trace"]?["build"]);
        using var pending = await host.GetAsync($"/api/videos/{operation}", key);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var complete = await host.GetAsync($"/api/videos/{operation}", key);
        var result = await Body(complete);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]?[0]?["data"]);
        Assert.Equal(640, (int?)result["providerMetadata"]?["hedra"]?["outputs"]?[0]?["width"]);
        Assert.DoesNotContain("signature=private", result.ToJsonString());
        using var failed = await host.GetAsync($"/api/videos/{operation}", key);
        var error = await Body(failed);
        Assert.Equal("error", (string?)error["status"]);
        Assert.Equal(43, (int?)error["providerMetadata"]?["hedra"]?["trace"]?["build"]);
    }

    [Fact]
    public async Task Hedra_edit_uploads_inline_images_and_passes_other_references_to_Hedra()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "cdn.hedra.test") return Binary("image/png");
            Assert.Equal("Key fixture", request.Headers["Authorization"]);
            if (request.Path == "/v3/files")
            {
                Assert.Contains("image/png", request.RawBody);
                return FixtureHost.Json("""{"url":"https://cdn.hedra.test/upload"}""");
            }
            if (request.Path == "/v3/models/picture")
            {
                var images = request.Body!["input"]!["images"]!;
                Assert.Equal("https://cdn.hedra.test/upload", (string?)images[0]?["url"]);
                Assert.Equal("https://input.example/reference.png", (string?)images[1]?["url"]);
                Assert.Equal("hedra-asset", (string?)images[2]?["asset_id"]);
                return FixtureHost.Json("""{"job_id":"edit"}""");
            }
            Assert.Equal("/v3/jobs/edit", request.Path);
            return FixtureHost.Json("""{"status":"COMPLETED","outputs":[{"url":"https://cdn.hedra.test/output"}],"trace":{"build":42}}""");
        }, deepbricksRegoloHedra: true);
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"hedra/picture","prompt":"Edit this","images":[{"image_url":"data:image/png;base64,AQID"},
                {"image_url":"https://input.example/reference.png"},{"file_id":"hedra-asset"}],"stream":true}
            """, ("x-hedra-key", "fixture"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", result);
        Assert.Contains("AQID", result);
        Assert.Contains("trace", result);
        Assert.DoesNotContain(host.Requests, request => request.Host == "input.example");
    }

    [Theory]
    [InlineData("voice", "audio/mpeg", "text")]
    [InlineData("picture", "image/png", "prompt")]
    public async Task Hedra_catalog_modalities_route_vercel_turns_to_media(string model, string mime, string textField)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v3/models") return HedraCatalog(request);
            if (request.Host == "cdn.hedra.test") return Binary(mime);
            Assert.Equal("Key fixture", request.Headers["Authorization"]);
            if (request.Path == $"/v3/models/{model}")
            {
                Assert.Equal("hello", (string?)request.Body!["input"]?[textField]);
                return FixtureHost.Json("""{"job_id":"media"}""");
            }
            Assert.Equal("/v3/jobs/media", request.Path);
            return FixtureHost.Json("""{"status":"COMPLETED","outputs":[{"url":"https://cdn.hedra.test/output"}],"trace":{"build":42}}""");
        }, deepbricksRegoloHedra: true);
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"hedra/{{model}}","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, ("x-hedra-key", "fixture"));
        var stream = await GatewayTests.Success(response);
        Assert.Contains(mime, stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("trace", stream);
        Assert.DoesNotContain(host.Requests, request => request.Path.Contains("/chat/completions", StringComparison.Ordinal));
    }

    private static HttpResponseMessage HedraCatalog(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("Key fixture", request.Headers["Authorization"]);
        return FixtureHost.Json("""{"data":[{"id":"text","modality":"text"},{"id":"picture","modality":"image"},{"id":"voice","modality":"audio"},{"id":"movie","modality":"video"}]}""");
    }

    private static HttpResponseMessage Binary(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
