using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class OpenCodeInferenceTests
{
    private static readonly (string, string) Console = ("x-opencodeconsole-key", "console-fixture");
    private static readonly (string, string) Go = ("x-opencodego-key", "go-fixture");

    [Fact]
    public async Task Discovery_is_credential_scoped_and_neither_old_ids_nor_unlisted_models_route()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/inference/v1/models" when request.Headers["Authorization"] == "Bearer console-fixture" => Catalog(false),
            "/inference/v1/models" => OpenCodeFixture.Models(false, ("workspace-b", "chat", "messages", "anthropic/v1", null)),
            "/inference/go/v1/models" when request.Headers["Authorization"] == "Bearer go-fixture" => Catalog(true),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var a = await host.GetAsync("/v1/models", Console, Go);
        var wire = await GatewayTests.Success(a);
        Assert.Contains("opencodeconsole/picture", wire);
        Assert.Contains("opencodego/vector", wire);
        Assert.DoesNotContain("opencodego/picture", wire);
        using var b = await host.GetAsync("/v1/models", (Console.Item1, "another-workspace"));
        var other = await GatewayTests.Success(b);
        Assert.Contains("opencodeconsole/workspace-b", other);
        Assert.DoesNotContain("opencodeconsole/picture", other);
        var former = "opencode" + "zen";
        foreach (var model in new[] { former + "/dialogue", "opencodeconsole/retired-model" })
        {
            using var refused = await host.PostAsync("/v1/chat/completions", $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}]}""", Console);
            Assert.False(refused.IsSuccessStatusCode);
        }
        Assert.DoesNotContain(host.Requests, request => request.Method == "POST");
    }

    [Theory]
    [InlineData(false, "/v1/embeddings")]
    [InlineData(true, "/api/embeddings")]
    public async Task Embeddings_use_the_product_path_without_session_and_preserve_usage(bool go, string route)
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return Catalog(go);
            Assert.Equal(OpenCodeFixture.Path("/v1/embeddings", go), request.Path);
            Assert.False(request.Headers.ContainsKey("x-opencode-session"));
            Assert.Equal("vector", (string?)request.Body!["model"]);
            Assert.Equal(2, (int?)request.Body["dimensions"]);
            return FixtureHost.Json("""{"object":"list","model":"vector","data":[{"object":"embedding","index":0,"embedding":[0.25,0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2,"cost":0,"opencode":{"billing_source":"go","allowance":0.002}}}""");
        });
        using var reply = await host.PostAsync(route, go ? """{"model":"opencodego/vector","values":["test"],"dimensions":2}"""
            : """{"model":"opencodeconsole/vector","input":"test","dimensions":2}""", go ? Go : Console);
        var body = await GatewayTests.Success(reply);
        Assert.Contains("0.25", body);
        Assert.Contains("0.002", body);
        Assert.Contains("billing_source", body);
    }

    [Fact]
    public async Task Gemini_chat_uses_live_api_not_the_slug_and_carries_final_usage_and_replay()
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return Catalog(true);
            Assert.Equal("/inference/go/google/v1beta/models/dialogue:streamGenerateContent", request.Path);
            Assert.Equal("caller-session", request.Headers["x-opencode-session"]);
            Assert.Equal("Streaik-Test/1.0", request.Headers["User-Agent"]);
            Assert.False(request.Headers.ContainsKey("x-fake-session"));
            Assert.Equal("hello", (string?)request.Body!["contents"]![0]!["parts"]![0]!["text"]);
            Assert.Equal(12, (int?)request.Body["generationConfig"]!["topK"]);
            return FixtureHost.Sse("""{"candidates":[{"index":0,"content":{"role":"model","parts":[{"text":"world","thoughtSignature":"opaque"}]}}]}""",
                """{"candidates":[{"index":0,"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":2,"candidatesTokenCount":3,"totalTokenCount":5,"cost":0,"opencode":{"billing_source":"go","allowance":0.01}}}""");
        });
        using var reply = await host.PostAsync("/api/chat", """
            {"id":"client-conversation","model":"opencodego/dialogue","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
              "providerMetadata":{"opencodego":{"generationConfig":{"topK":12}}}}
            """, Go, ("X-OpenCode-Session", "caller-session"), ("User-Agent", "Streaik-Test/1.0"), ("x-fake-session", "not-allowed"));
        var body = await GatewayTests.Success(reply);
        Assert.Contains("world", body);
        Assert.True(body.Contains("opaque", StringComparison.Ordinal), body);
        Assert.Contains("allowance", body);
    }

    [Theory]
    [InlineData("picture", "openai/v1/images/generations")]
    [InlineData("gem-picture", "google/v1beta/models/gem-picture:generateContent")]
    [InlineData("xai-picture", "xai/v1/images/generations")]
    [InlineData("mm-picture", "minimax/v1/images/generations")]
    [InlineData("seed-picture", "openrouter/api/v1/images")]
    public async Task Image_generation_dispatches_to_the_native_family(string model, string path)
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return Catalog(false);
            Assert.Equal("/inference/" + path, request.Path);
            if (model == "gem-picture")
            {
                Assert.Equal("a painting", (string?)request.Body!["contents"]![0]!["parts"]![0]!["text"]);
                return FixtureHost.Json("""{"candidates":[{"content":{"parts":[{"thought":true,"inlineData":{"mimeType":"image/png","data":"AAAA"}},{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}],"usageMetadata":{"cost":0.2,"opencode":{"billing_source":"balance"}}}""");
            }
            Assert.Equal("a painting", (string?)request.Body!["prompt"]);
            Assert.Equal(model, (string?)request.Body!["model"]);
            return FixtureHost.Json("""{"created":1,"output_format":"png","data":[{"b64_json":"AQID"}],"usage":{"input_tokens":1,"cost":0.2,"opencode":{"billing_source":"balance"}}}""");
        });
        using var reply = await host.PostAsync("/v1/images/generations", $$"""{"model":"opencodeconsole/{{model}}","prompt":"a painting"}""", Console);
        var body = await GatewayTests.Success(reply);
        Assert.Contains("AQID", body);
        Assert.Contains("billing_source", body);
        Assert.DoesNotContain("AAAA", body);
    }

    [Fact]
    public async Task Gemini_image_stream_keeps_native_chunks_and_final_billing()
    {
        await using var host = await Start(request => request.Method == "GET" ? Catalog(false) : FixtureHost.Sse(
            """{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}""",
            """{"usageMetadata":{"cost":0.05,"opencode":{"billing_source":"balance"}}}"""));
        using var reply = await host.PostAsync("/v1/images/generations", """{"model":"opencodeconsole/gem-picture","prompt":"a painting","stream":true}""", Console);
        var body = await GatewayTests.Success(reply);
        Assert.Contains("AQID", body);
        Assert.Contains("usageMetadata", body);
        Assert.Contains("0.05", body);
        Assert.DoesNotContain("ended unexpectedly", body);
        Assert.Contains(host.Requests, request => request.Path.EndsWith(":streamGenerateContent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Video_poll_uses_same_origin_openrouter_content_and_preserves_charge()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/inference/v1/models" => Catalog(false),
            "/inference/openrouter/api/v1/videos" => FixtureHost.Json("""{"id":"video-fixture","status":"pending"}"""),
            "/inference/openrouter/api/v1/videos/video-fixture" => FixtureHost.Json("""
                {"id":"video-fixture","status":"completed","unsigned_urls":["https://opencode.ai/inference/openrouter/api/v1/videos/video-fixture/content?index=0"],"usage":{"cost":0.3,"opencode":{"billing_source":"balance"}}}
                """),
            "/inference/openrouter/api/v1/videos/video-fixture/content?index=0" when request.Headers["Authorization"] == "Bearer console-fixture"
                => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var create = await host.PostAsync("/api/videos", """{"model":"opencodeconsole/movie","prompt":"a silent film","duration":5}""", Console);
        var ticket = JsonNode.Parse(await GatewayTests.Success(create))!;
        using var poll = await host.GetAsync($"/api/videos/{ticket["operation"]}", Console);
        var body = await GatewayTests.Success(poll);
        Assert.Contains("AQID", body);
        Assert.Contains("billing_source", body);
    }

    [Fact]
    public async Task Speech_sse_keeps_native_voice_objects_and_final_billing()
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return Catalog(false);
            Assert.Equal("/inference/openai/v1/audio/speech", request.Path);
            Assert.Equal("speaker-a", (string?)request.Body!["voice"]!["id"]);
            Assert.Equal("sse", (string?)request.Body["stream_format"]);
            return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID"}""",
                """{"type":"speech.audio.done","usage":{"characters":5,"cost":0.0001,"opencode":{"billing_source":"balance"}}}""");
        });
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"opencodeconsole/speaker","input":"hello","voice":{"id":"speaker-a"},"stream_format":"sse"}""", Console);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("characters", wire);
        Assert.Contains("billing_source", wire);
    }

    [Fact]
    public async Task Transcription_preserves_repeated_fields_and_final_duration_usage()
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return Catalog(false);
            Assert.Equal("/inference/openai/v1/audio/transcriptions", request.Path);
            Assert.Contains("name=languages[]", request.RawBody!.Replace("\"", "", StringComparison.Ordinal));
            Assert.Contains("name=keywords[]", request.RawBody!.Replace("\"", "", StringComparison.Ordinal));
            Assert.Contains("fr", request.RawBody);
            Assert.Contains("fixture-term", request.RawBody);
            Assert.Contains("verbose_json", request.RawBody);
            return FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello"}""",
                """{"type":"transcript.text.done","text":"hello","usage":{"type":"duration","seconds":3.2,"cost":0.00024,"opencode":{"billing_source":"balance"}}}""");
        });
        using var form = new MultipartFormDataContent
        {
            { new StringContent("opencodeconsole/listener"), "model" },
            { new StringContent("true"), "stream" },
            { new StringContent("verbose_json"), "response_format" },
            { new StringContent("en"), "languages[]" },
            { new StringContent("fr"), "languages[]" },
            { new StringContent("fixture-term"), "keywords[]" },
            { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav" }
        };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Console);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("3.2", wire);
        Assert.Contains("0.00024", wire);
    }

    private static HttpResponseMessage Catalog(bool go) => OpenCodeFixture.Models(go,
        ("dialogue", "chat", "generate-content", "google/v1beta", null),
        ("vector", "embedding", "embeddings", "openai/v1", null),
        ("picture", "image", "images", "openai/v1", null),
        ("gem-picture", "image", "images", "google/v1beta", null),
        ("xai-picture", "image", "images", "xai/v1", null),
        ("mm-picture", "image", "images", "minimax/v1", null),
        ("seed-picture", "image", "images", "openrouter/api/v1", null),
        ("movie", "video", "videos", "openrouter/api/v1", null),
        ("speaker", "speech", "speech", "openai/v1", null),
        ("listener", "transcription", "transcriptions", "openai/v1", null));

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddOpenCodeConsole().AddOpenCodeGo().AddStreaikReferences(),
            additionalHttpClients: ["opencodeconsole", "opencodego", "opencodeconsole-assets"]);
}
