using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class EvidenceMDEvrocEverypixelLabsTests
{
    private static readonly (string, string) Evidence = ("X-EvidenceMD-Key", "evidence-fixture");
    private static readonly (string, string) Evroc = ("X-Evroc-Key", "evroc-fixture");
    private static readonly (string, string) Everypixel = ("X-EverypixelLabs-Key", "user:pass");

    [Fact]
    public async Task Catalogs_are_credential_scoped_and_preserve_model_modalities()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("models.think.evroc.com", "/v1/models"), (request.Host, request.Path));
            Assert.Equal("Bearer evroc-fixture", request.Headers["Authorization"]);
            return FixtureHost.Json("""{"data":[{"id":"vendor/llm"},{"id":"vendor/whisper-large"},{"id":"vendor/e5-large"}]}""");
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        using var scoped = await host.GetAsync("/v1/models", Evidence, Evroc, Everypixel);
        var models = (await Json(scoped))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Equal("language", models["evidencemd/evidencemd-pro"]);
        Assert.Equal("language", models["evroc/vendor/llm"]);
        Assert.Equal("embedding", models["evroc/vendor/e5-large"]);
        Assert.Equal("transcription", models["evroc/vendor/whisper-large"]);
        Assert.Equal("speech", models["everypixellabs/tts_create"]);
        Assert.Equal("transcription", models["everypixellabs/transcribe"]);
        Assert.Equal("video", models["everypixellabs/ltx23"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false, "diagnostics")]
    [InlineData("/v1/chat/completions", true, "diagnostics")]
    [InlineData("/v1/responses", false, "completed")]
    [InlineData("/v1/messages", true, "message_stop")]
    [InlineData("/api/chat", true, "text-delta")]
    public async Task EvidenceMD_uses_one_compatible_endpoint_for_all_text_protocols(string route, bool stream, string expected)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("evidencemd.ai", "/api/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer evidence-fixture", request.Headers["Authorization"]);
            Assert.Equal("evidencemd-pro", (string?)request.Body!["model"]);
            Assert.Equal("hi", (string?)request.Body["messages"]!.AsArray().Last()!["content"]);
            Assert.True((bool?)request.Body["thinking"]!["enabled"]);
            Assert.Null(request.Body["evidencemd"]);
            return stream
                ? FixtureHost.Sse("""{"id":"c","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"hello"}}],"diagnostics":{"detail":[5]}}""",
                    """{"id":"c","created":1,"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
                : FixtureHost.Json("""{"id":"c","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"diagnostics":{"detail":[5]}}""");
        });
        var body = JsonNode.Parse(route switch
        {
            "/v1/responses" => """{"input":"hi"}""",
            "/v1/messages" => """{"max_tokens":20,"messages":[{"role":"user","content":"hi"}]}""",
            "/api/chat" => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
            _ => """{"messages":[{"role":"user","content":[{"type":"text","text":"hi"}]}]}"""
        })!.AsObject();
        body["model"] = "evidencemd/evidencemd-pro";
        var native = JsonNode.Parse("""{"thinking":{"enabled":true}}""");
        if (route == "/api/chat") body["providerMetadata"] = new JsonObject { ["evidencemd"] = native };
        else { body["evidencemd"] = native; body["stream"] = stream; }
        using var response = await host.PostAsync(route, body.ToJsonString(), Evidence);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(expected, wire);
        Assert.Contains("diagnostics", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Evroc_embeddings_and_transcription_pass_native_options_and_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("models.think.evroc.com", request.Host);
            Assert.Equal("Bearer evroc-fixture", request.Headers["Authorization"]);
            if (request.Path == "/v1/embeddings")
            {
                Assert.Equal("vendor/e5-large", (string?)request.Body!["model"]);
                Assert.Equal("query", (string?)request.Body["task"]);
                return FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"diagnostics":{"rank":3}}""");
            }
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("vendor/whisper-large", request.RawBody);
            Assert.Contains("native prompt", request.RawBody);
            Assert.Contains("verbose_json", request.RawBody);
            return FixtureHost.Json("""{"text":"hello","language":"en","duration":1.25,"segments":[{"text":"hello","start":0,"end":1.25}],"diagnostics":[2]}""");
        });
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"evroc/vendor/e5-large","values":["hello"],"providerOptions":{"evroc":{"task":"query"}}}
            """, Evroc);
        Assert.Contains("diagnostics", await GatewayTests.Success(embedding));

        using var transcription = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"evroc/vendor/whisper-large","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"providerOptions":{"evroc":{"prompt":"native prompt"}}}
            """, Evroc);
        var wire = await GatewayTests.Success(transcription);
        Assert.Contains("hello", wire);
        Assert.Contains("\"segments\":null", wire);
        Assert.Contains("diagnostics", wire);
    }

    [Fact]
    public async Task EverypixelLabs_image_tasks_pass_options_and_keep_raw_job_metadata_without_credentials()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example") { Assert.Empty(request.Headers); return Asset("image/webp"); }
            if (request.Path == "/v1/status?task_id=image%2B1")
            {
                Assert.Empty(request.Headers);
                return FixtureHost.Json("""{"status":"SUCCESS","result":{"images":[{"url":"https://media.example/out.webp?signature=secret"}]},"debug":{"ranks":[1,null]}}""");
            }
            AssertBasic(request);
            Assert.Equal("gemini-3-pro", (string?)request.Body!["model"]);
            if (request.Path == "/v1/image_edit")
            {
                Assert.Equal("square", (string?)request.Body["image_size"]);
                Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["image_urls"]![0]);
                Assert.True((bool?)request.Body["future"]!["flag"]);
            }
            else Assert.Equal("/v1/image_generate", request.Path);
            return FixtureHost.Json("""{"task_id":"image+1","status":"PENDING","queue":{"rank":4},"authorization":"Basic dXNlcjpwYXNz"}""");
        });
        using var edit = await host.PostAsync("/api/images", """
            {"model":"everypixellabs/gemini-3-pro","prompt":"edit","aspectRatio":"1:1","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"everypixellabs":{"future":{"flag":true},"model":"forged"}}}
            """, Everypixel);
        var body = await Json(edit);
        Assert.Equal("data:image/webp;base64,AQID", (string?)body["images"]![0]);
        var metadata = body["providerMetadata"]!["everypixellabs"]!;
        Assert.Equal(4, (int?)metadata["create"]!["queue"]!["rank"]);
        Assert.Equal(1, (int?)metadata["poll"]!["debug"]!["ranks"]![0]);
        Assert.DoesNotContain("signature=secret", metadata.ToJsonString());
        Assert.Null(metadata["create"]!["authorization"]);
        using var generation = await host.PostAsync("/v1/images/generations", """
            {"model":"everypixellabs/gemini-3-pro","prompt":"draw","stream":true}
            """, Everypixel);
        var wire = await GatewayTests.Success(generation);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("debug", wire);
    }

    [Fact]
    public async Task EverypixelLabs_audio_surfaces_keep_options_and_buffered_output()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example") { Assert.Empty(request.Headers); return Asset("audio/mpeg"); }
            if (request.Path == "/v1/status?task_id=speech")
                return FixtureHost.Json("""{"status":"SUCCESS","result":{"audio_url":"https://media.example/out.mp3"},"timings":[8]}""");
            if (request.Path == "/v1/status?task_id=transcript")
                return FixtureHost.Json("""{"status":"SUCCESS","result":{"text":"hello","language":"en","duration":1.25},"quality":[8]}""");
            AssertBasic(request);
            if (request.Path == "/v1/tts_create")
            {
                Assert.Equal("hello", (string?)request.Body!["text"]);
                Assert.Equal("Ava", (string?)request.Body["speaker"]);
                Assert.Equal("warm", (string?)request.Body["style"]);
                return FixtureHost.Json("""{"task_id":"speech","status":"PENDING"}""");
            }
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Equal("data:audio/wav;base64,AQID", (string?)request.Body!["audio_url"]);
            Assert.Equal("en", (string?)request.Body["language"]);
            return FixtureHost.Json("""{"task_id":"transcript","status":"PENDING"}""");
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"everypixellabs/tts_create","text":"hello","voice":"Ava","outputFormat":"wav","providerOptions":{"everypixellabs":{"style":"warm"}}}
            """, Everypixel);
        var audio = await Json(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Equal("audio/mpeg", (string?)audio["audio"]!["mediaType"]);
        Assert.Equal(8, (int?)audio["providerMetadata"]!["everypixellabs"]!["poll"]!["timings"]![0]);

        using var bridge = await host.PostAsync("/v1/responses", """
            {"model":"everypixellabs/tts_create","input":"hello","everypixellabs":{"speaker":"Ava","style":"warm"}}
            """, Everypixel);
        Assert.Contains("timings", await GatewayTests.Success(bridge));

        using var transcript = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"everypixellabs/transcribe","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"providerOptions":{"everypixellabs":{"language":"en"}}}
            """, Everypixel);
        var wire = await GatewayTests.Success(transcript);
        Assert.Contains("hello", wire);
        Assert.Contains("quality", wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EverypixelLabs_video_reports_pending_and_terminal_job_states(bool fail)
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example") { Assert.Empty(request.Headers); return Asset("video/mp4"); }
            if (request.Path == "/v1/status?task_id=video")
            {
                if (Interlocked.Increment(ref polls) == 1) return FixtureHost.Json("""{"status":"STARTED","progress":{"percent":20}}""");
                return fail ? FixtureHost.Json("""{"status":"REVOKED","detail":["cancelled"]}""")
                    : FixtureHost.Json("""{"status":"SUCCESS","result":{"video_url":"https://media.example/result.mp4"},"detail":["encoded"]}""");
            }
            AssertBasic(request);
            Assert.Equal("/v1/video_generate", request.Path);
            Assert.Equal("ltx23", (string?)request.Body!["model"]);
            Assert.Equal("hello", (string?)request.Body["prompt"]);
            Assert.Equal(5, (int?)request.Body["duration"]);
            Assert.Equal("https://media.example/first.png", (string?)request.Body["image_url"]);
            Assert.True((bool?)request.Body["future"]!["flag"]);
            return FixtureHost.Json("""{"task_id":"video","status":"PENDING"}""");
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"everypixellabs/ltx23","prompt":"hello","duration":5,
             "image":{"type":"url","url":"https://media.example/first.png","mediaType":"image/png"},
             "providerOptions":{"everypixellabs":{"future":{"flag":true},"prompt":"forged"}}}
            """, Everypixel);
        var operation = (string)(await Json(start))["operation"]!;
        Assert.StartsWith("everypixellabs/", operation);
        using var pending = await host.GetAsync("/api/videos/" + operation, Everypixel);
        Assert.Equal(20, (int?)(await Json(pending))["providerMetadata"]!["everypixellabs"]!["poll"]!["progress"]!["percent"]);
        using var finished = await host.GetAsync("/api/videos/" + operation, Everypixel);
        var result = await Json(finished);
        Assert.Equal(fail ? "cancelled" : "encoded", (string?)result["providerMetadata"]!["everypixellabs"]!["poll"]!["detail"]![0]);
        if (fail) Assert.NotNull(result["error"]);
        else Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
    }

    private static void AssertBasic(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.everypixel.com", request.Host);
        Assert.Equal("Basic dXNlcjpwYXNz", request.Headers["Authorization"]);
    }

    private static HttpResponseMessage Asset(string contentType) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(contentType) } } };

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), evidenceMDEvrocEverypixelLabs: true);
}
