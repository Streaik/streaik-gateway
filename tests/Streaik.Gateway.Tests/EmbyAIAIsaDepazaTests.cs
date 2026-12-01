using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class EmbyAIAIsaDepazaTests
{
    private static readonly (string, string) EmbyKey = ("x-embyai-key", "emby-key");
    private static readonly (string, string) AIsaKey = ("x-aisa-key", "aisa-key");
    private static readonly (string, string) DepazaKey = ("x-depaza-key", "depaza-key");

    [Fact]
    public async Task Lists_models_with_native_limits_rerank_transcription_and_catalog_rates()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            return request.Host switch
            {
                "api.emby.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/emby","context_length":8192,"max_output_tokens":1024}]}"""),
                "api.aisa.one" => FixtureHost.Json("""{"data":[{"id":"test-embed","type":"embedding"}]}"""),
                "depaza.eu" => FixtureHost.Json("""{"data":[{"id":"lite","context_window":32768,"max_output_tokens":4096}]}"""),
                _ => throw new InvalidOperationException(request.Host)
            };
        }, embyAIAIsaDepaza: true);
        using var response = await host.GetAsync("/v1/models", EmbyKey, AIsaKey, DepazaKey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var emby = Find("embyai/vendor/emby");
        Assert.Equal(8192, (int?)emby["context_window"]);
        Assert.Equal(1024, (int?)emby["max_tokens"]);
        Assert.Equal("embedding", (string?)Find("aisa/test-embed")["type"]);
        Assert.Equal("reranking", (string?)Find("aisa/jina-reranker-v3")["type"]);
        Assert.Equal("transcription", (string?)Find("depaza/transcribe")["type"]);
        var lite = Find("depaza/lite");
        Assert.Equal(32768, (int?)lite["context_window"]);
        Assert.Equal(0.00000056m, decimal.Parse(lite["pricing"]!["input"]!.ToString(), CultureInfo.InvariantCulture));
        Assert.Equal(3, host.Requests.Count);

        JsonNode Find(string id) => Assert.Single(models, model => (string?)model?["id"] == id)!;
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", true)]
    [InlineData("/api/chat", true)]
    public async Task Emby_chat_and_translations_use_single_non_streaming_request(string path, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.emby.ai", request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer emby-key", request.Headers["Authorization"]);
            Assert.Equal("vendor/emby", (string?)request.Body!["model"]);
            Assert.False(request.Stream);
            Assert.NotEqual(true, (bool?)request.Body["stream"]);
            Assert.Null(request.Body["stream_options"]);
            if (path is "/api/chat" or "/v1/chat/completions") Assert.True((bool?)request.Body["future"]!["enabled"]);
            return FixtureHost.Json("""
                {"id":"chat_emby","object":"chat.completion","created":1,"model":"vendor/emby","choices":[{"index":0,"message":{"role":"assistant","content":"hello","vendor_message":{"signal":true}},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4},"vendor_reply":{"trace":"emby-1"}}
                """);
        }, embyAIAIsaDepaza: true);
        var body = path switch
        {
            "/v1/responses" => """{"model":"embyai/vendor/emby","input":"question","stream":true}""",
            "/v1/messages" => """{"model":"embyai/vendor/emby","messages":[{"role":"user","content":"question"}],"max_tokens":32,"stream":true}""",
            "/api/chat" => """{"model":"embyai/vendor/emby","id":"c","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"question"}]}],"providerMetadata":{"embyai":{"future":{"enabled":true}}}}""",
            _ => $$"""{"model":"embyai/vendor/emby","messages":[{"role":"user","content":"question"}],"stream":{{(stream ? "true" : "false")}},"embyai":{"future":{"enabled":true} } }"""
        };
        using var response = await host.PostAsync(path, body, EmbyKey);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        if (path == "/v1/chat/completions")
        {
            Assert.Contains("vendor_reply", output);
            Assert.Contains("vendor_message", output);
            if (stream) Assert.Contains("[DONE]", output);
        }
        if (path == "/v1/responses") Assert.Contains("response.completed", output);
        if (path == "/v1/messages") Assert.Contains("message_stop", output);
        if (path == "/api/chat") Assert.Contains("text-delta", output);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("aisa", "api.aisa.one", false)]
    [InlineData("aisa", "api.aisa.one", true)]
    [InlineData("depaza", "depaza.eu", false)]
    [InlineData("depaza", "depaza.eu", true)]
    public async Task AIsa_and_Depaza_use_native_messages(string provider, string upstream, bool stream)
    {
        var key = provider == "aisa" ? AIsaKey : DepazaKey;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstream, request.Host);
            Assert.Equal("/v1/messages", request.Path);
            Assert.Equal($"Bearer {key.Item2}", request.Headers["Authorization"]);
            Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal("fixture", request.Headers["anthropic-beta"]);
            Assert.Equal("lite", (string?)request.Body!["model"]);
            Assert.Equal(7, (int?)request.Body["vendor_flag"]![0]);
            Assert.Null(request.Body[provider]);
            Assert.Equal(stream, request.Stream);
            return FixtureHost.Reply(request);
        }, embyAIAIsaDepaza: true);
        using var response = await host.PostAsync("/v1/messages", $$"""
            {"model":"{{provider}}/lite","max_tokens":30,"messages":[{"role":"user","content":"hello"}],
             "stream":{{(stream ? "true" : "false")}},"{{provider}}":{"vendor_flag":[7]} }
            """, key, ("anthropic-beta", "fixture"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_content", output);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("aisa", "api.aisa.one", "/v1/responses")]
    [InlineData("depaza", "depaza.eu", "/v1/responses")]
    [InlineData("aisa", "api.aisa.one", "/api/chat")]
    [InlineData("depaza", "depaza.eu", "/api/chat")]
    public async Task AIsa_and_Depaza_translate_responses_and_vercel_through_chat(string provider, string upstream, string path)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstream, request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("lite", (string?)request.Body!["model"]);
            Assert.Equal("x", (string?)request.Body["future_mode"]!["nested"]);
            Assert.Equal(path == "/api/chat", request.Stream);
            return FixtureHost.Reply(request);
        }, embyAIAIsaDepaza: true);
        var body = path == "/v1/responses"
            ? $$"""{"model":"{{provider}}/lite","input":"hello","{{provider}}":{"future_mode":{"nested":"x"} } }"""
            : $$"""{"model":"{{provider}}/lite","id":"c","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"{{provider}}":{"future_mode":{ "nested":"x" } } } }""";
        using var response = await host.PostAsync(path, body, provider == "aisa" ? AIsaKey : DepazaKey);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AIsa_embeddings_and_reranking_preserve_raw_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.aisa.one", request.Host);
            Assert.Equal("Bearer aisa-key", request.Headers["Authorization"]);
            Assert.Equal("native", (string?)request.Body!["future"]!["mode"]);
            if (request.Path == "/v1/embeddings")
            {
                Assert.Equal("test-embed", (string?)request.Body["model"]);
                Assert.Equal("one", (string?)request.Body["input"]![0]);
                return FixtureHost.Json("""{"object":"list","model":"test-embed","data":[{"index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"diagnostics":{"version":2}}""");
            }
            Assert.Equal("/v1/rerank", request.Path);
            Assert.Equal("jina-reranker-v3", (string?)request.Body["model"]);
            Assert.Equal(2, (int?)request.Body["top_n"]);
            Assert.Equal("question", (string?)request.Body["query"]);
            return FixtureHost.Json("""{"id":"rank_1","results":[{"index":0,"relevance_score":0.2},{"index":1,"score":0.9}],"diagnostics":{"version":3}}""");
        }, embyAIAIsaDepaza: true);
        using var embed = await host.PostAsync("/api/embeddings", """
            {"model":"aisa/test-embed","values":["one"],"providerOptions":{"aisa":{"future":{"mode":"native"}}}}
            """, AIsaKey);
        var vectors = JsonNode.Parse(await GatewayTests.Success(embed))!;
        Assert.Equal(0.5, (double?)vectors["embeddings"]![0]![0]);
        Assert.Equal(2, (int?)vectors["response"]!["body"]!["diagnostics"]!["version"]);

        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"aisa/jina-reranker-v3","query":"question","topN":2,"documents":{"type":"text","values":["one","two"]},
             "providerOptions":{"aisa":{"future":{"mode":"native"},"query":"ignored"}}}
            """, AIsaKey);
        var ranks = JsonNode.Parse(await GatewayTests.Success(rerank))!;
        Assert.Equal(1, (int?)ranks["ranking"]![0]!["index"]);
        Assert.Equal(3, (int?)ranks["providerMetadata"]!["aisa"]!["diagnostics"]!["version"]);
    }

    [Fact]
    public async Task AIsa_image_generation_streams_each_buffered_result_and_keeps_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.aisa.one", request.Host);
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.False(request.Stream);
            Assert.Null(request.Body!["stream"]);
            Assert.Equal(2, (int?)request.Body["n"]);
            Assert.True((bool?)request.Body["vendor"]!["detail"]);
            return FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID","vendor_id":"first"},{"b64_json":"BAUG"}],"diagnostics":{"version":2}}""");
        }, embyAIAIsaDepaza: true);
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"aisa/image","prompt":"waves","stream":true,"n":2,"aisa":{"vendor":{"detail":true},"n":12}}
            """, AIsaKey);
        var output = await GatewayTests.Success(response);
        Assert.Contains("AQID", output);
        Assert.Contains("BAUG", output);
        Assert.Contains("vendor_id", output);
        Assert.Contains("providerMetadata", output);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AIsa_image_edits_send_multipart_and_download_inline_assets_without_credentials()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "image.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("x-aisa-key"));
                Assert.Equal("GET", request.Method);
                return Asset("image/png");
            }
            Assert.Equal("/v1/images/edits", request.Path);
            Assert.Equal("Bearer aisa-key", request.Headers["Authorization"]);
            Assert.Contains("name=image;", request.RawBody);
            Assert.Contains("name=mask;", request.RawBody);
            Assert.Contains("name=vendor_mode", request.RawBody);
            Assert.Contains("precise", request.RawBody);
            return FixtureHost.Json("""{"data":[{"url":"https://image.example.com/output.png","extra":{"kind":"edit"}}]}""");
        }, embyAIAIsaDepaza: true);
        using var response = await host.PostAsync("/api/images", """
            {"model":"aisa/image","prompt":"waves","files":[{"type":"file","data":"AQID","mediaType":"image/png"}],
             "mask":{"type":"file","data":"AQID","mediaType":"image/png"},"providerOptions":{"aisa":{"vendor_mode":"precise"}}}
            """, AIsaKey);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal("edit", (string?)result["providerMetadata"]!["aisa"]!["data"]![0]!["extra"]!["kind"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task AIsa_video_uses_native_task_status_and_keeps_nested_diagnostics()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "video.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Asset("video/mp4");
            }
            Assert.Equal("api.aisa.one", request.Host);
            Assert.Equal("Bearer aisa-key", request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("/v1/video/generations", request.Path);
                Assert.Equal("fixture-video", (string?)request.Body!["model"]);
                Assert.Equal("waves", (string?)request.Body["prompt"]);
                Assert.Equal(8, (int?)request.Body["duration"]);
                Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["frame_images"]![0]!["image"]);
                Assert.Equal("native", (string?)request.Body["future"]!["mode"]);
                return FixtureHost.Json("""{"data":{"task_id":"job-1","status":"queued"},"details":{"region":"eu"}}""");
            }
            Assert.Equal("/v1/video/generations/job-1", request.Path);
            return Interlocked.Increment(ref polls) == 1
                ? FixtureHost.Json("""{"data":{"status":"processing","info":{"progress":42}}}""")
                : FixtureHost.Json("""{"data":{"status":"SUCCEEDED","info":{"progress":100}},"result":[{"video_url":"https://video.example.com/final.mp4?signature=private"}]}""");
        }, configure: services => services.AddStreaikReferences(), embyAIAIsaDepaza: true);
        using var start = await host.PostAsync("/api/videos", """
            {"model":"aisa/fixture-video","prompt":"waves","duration":8,"frameImages":[{"frameType":"first_frame","image":{"type":"file","data":"AQID","mediaType":"image/png"}}],
             "providerOptions":{"aisa":{"future":{"mode":"native"},"model":"ignored"}}}
            """, AIsaKey);
        var operation = JsonNode.Parse(await GatewayTests.Success(start))!;
        Assert.Equal("eu", (string?)operation["providerMetadata"]!["aisa"]!["details"]!["region"]);
        using var pending = await host.GetAsync($"/api/videos/{operation["operation"]}", AIsaKey);
        var waiting = JsonNode.Parse(await GatewayTests.Success(pending))!;
        Assert.Equal("pending", (string?)waiting["status"]);
        Assert.Equal(42, (int?)waiting["providerMetadata"]!["aisa"]!["data"]!["info"]!["progress"]);
        using var completed = await host.GetAsync($"/api/videos/{operation["operation"]}", AIsaKey);
        var output = await GatewayTests.Success(completed);
        var result = JsonNode.Parse(output)!;
        Assert.Contains("AQID", output);
        Assert.DoesNotContain("signature=private", output);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(100, (int?)result["providerMetadata"]!["aisa"]!["data"]!["info"]!["progress"]);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Depaza_transcription_sends_base64_json_and_returns_raw_provider_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("depaza.eu", request.Host);
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Equal("Bearer depaza-key", request.Headers["Authorization"]);
            Assert.Equal("AQID", (string?)request.Body!["audio"]);
            Assert.Equal("audio.wav", (string?)request.Body["filename"]);
            Assert.Equal("da", (string?)request.Body["language"]);
            Assert.Equal(1, (int?)request.Body["future"]!["options"]![0]);
            Assert.Null(request.Body["model"]);
            var result = FixtureHost.Json("""{"text":"hej","language":"da","diagnostics":{"revision":"eu-1"}}""");
            result.Headers.Add("X-Request-Id", "transcribe-1");
            result.Headers.Add("Set-Cookie", "session=private");
            return result;
        }, embyAIAIsaDepaza: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"depaza/transcribe","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"depaza":{"audio":"ignored","language":"da","future":{"options":[1]}}}}
            """, DepazaKey);
        var output = await GatewayTests.Success(response);
        var result = JsonNode.Parse(output)!;
        Assert.Equal("hej", (string?)result["text"]);
        Assert.Equal("eu-1", (string?)result["providerMetadata"]!["depaza"]!["diagnostics"]!["revision"]);
        Assert.Contains("transcribe-1", output);
        Assert.DoesNotContain("session=private", output);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Depaza_openai_transcription_adapts_multipart_without_losing_scoped_options()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Equal("AQID", (string?)request.Body!["audio"]);
            Assert.Equal("custom.wav", (string?)request.Body["filename"]);
            Assert.True((bool?)request.Body["tuning"]!["enabled"]);
            Assert.Null(request.Body["providerOptions"]);
            Assert.Null(request.Body["response_format"]);
            return FixtureHost.Json("""{"text":"hej"}""");
        }, embyAIAIsaDepaza: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("depaza/transcribe"), "model");
        form.Add(new StringContent("json"), "response_format");
        form.Add(new StringContent("""{"depaza":{"filename":"custom.wav","tuning":{"enabled":true}}}"""), "providerOptions");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "upload.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, DepazaKey);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("hej", (string?)result["text"]);
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage Asset(string mediaType)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } } };
}
