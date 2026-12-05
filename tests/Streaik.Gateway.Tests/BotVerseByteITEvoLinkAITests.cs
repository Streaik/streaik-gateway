using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class BotVerseByteITEvoLinkAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Jobs = "/v1/jobs/";
    private static readonly (string, string) BotVerse = ("X-BotVerse-Key", "bot-fixture");
    private static readonly (string, string) ByteIT = ("X-ByteIT-Key", "byte-fixture");
    private static readonly (string, string) Evo = ("X-EvoLinkAI-Key", "evo-fixture");

    [Fact]
    public async Task Models_are_credential_scoped_and_preserve_existing_native_IDs()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.evolink.ai", "/v1/models"), (request.Host, request.Path));
            AssertBearer(request, Evo);
            return FixtureHost.Json("""
                {"data":[{"id":"vendor/Text"},{"id":"vendor/image-preview","type":"language"},
                {"id":"vendor/NewImage","type":"image"},{"id":"custom-video-generation"},{"id":"qwen3-tts-vd"},{"id":"vendor/hidden","active":false}]}
                """);
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var credentialed = await host.GetAsync("/v1/models", BotVerse, ByteIT, Evo);
        var models = (await Json(credentialed))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!, item => (string?)item!["type"]);
        Assert.Equal("language", models["botverse/Agent"]);
        Assert.Equal("language", models["byteit/parse"]);
        Assert.Equal("language", models["byteit/extract"]);
        Assert.Equal("language", models["byteit/classification"]);
        Assert.Equal("language", models["byteit/custom"]);
        Assert.Equal("language", models["evolinkai/vendor/Text"]);
        Assert.Equal("language", models["evolinkai/vendor/image-preview"]);
        Assert.Equal("language", models["evolinkai/evolink/auto"]);
        Assert.Equal("image", models["evolinkai/vendor/NewImage"]);
        Assert.Equal("video", models["evolinkai/custom-video-generation"]);
        Assert.Equal("speech", models["evolinkai/qwen3-tts-vd"]);
        Assert.False(models.ContainsKey("evolinkai/vendor/hidden"));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false, "bot reply")]
    [InlineData(Chat, true, "[DONE]")]
    [InlineData(Responses, true, "response.completed")]
    [InlineData(Messages, false, "end_turn")]
    [InlineData(Messages, true, "message_stop")]
    [InlineData(Vercel, true, "text-delta")]
    public async Task BotVerse_bridges_a_single_generation_and_keeps_raw_quota(string route, bool stream, string terminal)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("botverse.duckdns.org", "/api/v1/agents/me/generate"), (request.Host, request.Path));
            AssertBearer(request, BotVerse);
            Assert.Equal("instructions:\nhelp\n\nuser: hello", (string?)request.Body!["prompt"]);
            Assert.Equal(12, (int?)request.Body["max_tokens"]);
            Assert.True((bool?)request.Body["future"]!["flags"]![0]);
            Assert.Null(request.Body["model"]);
            Assert.Null(request.Body["stream"]);
            Assert.Null(request.Body["byteit"]);
            return FixtureHost.Json("""{"text":"bot reply","model":"vendor/Model","tokens_used":3,"remaining_today":21,"raw_quota":{"detail":[null,4]}}""");
        });
        var body = JsonNode.Parse(route switch
        {
            Chat => """{"messages":[{"role":"system","content":"help"},{"role":"user","content":"hello"}],"max_tokens":12}""",
            Responses => """{"instructions":"help","input":"hello","max_output_tokens":12}""",
            Messages => """{"system":"help","messages":[{"role":"user","content":"hello"}],"max_tokens":12}""",
            _ => """{"messages":[{"id":"sys","role":"system","parts":[{"type":"text","text":"help"}]},{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"maxOutputTokens":12}"""
        })!.AsObject();
        body["model"] = "botverse/Agent";
        var options = JsonNode.Parse("""{"prompt":"not forwarded","model":"not forwarded","future":{"flags":[true,3]}}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["botverse"] = options, ["byteit"] = new JsonObject { ["private"] = true } };
        else { body["stream"] = stream; body["botverse"] = options; }
        using var response = await host.PostAsync(route, body.ToJsonString(), BotVerse, ByteIT);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("bot reply", wire);
        Assert.Contains(terminal, wire);
        Assert.Contains("raw_quota", wire);
        Assert.Contains("remaining_today", wire);
        Assert.DoesNotContain("byte-fixture", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task BotVerse_validates_tools_and_does_not_use_another_providers_key()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream expected."));
        using var missing = await host.PostAsync(Chat, """{"model":"botverse/Agent","messages":[{"role":"user","content":"hello"}]}""", ByteIT);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var invalid = await host.PostAsync(Chat, """{"model":"botverse/Agent","messages":[{"role":"user","content":"hello"}],"response_format":{"type":"json_object"}}""", BotVerse);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "[DONE]")]
    [InlineData(Responses, "response.completed")]
    [InlineData(Messages, "message_stop")]
    [InlineData(Vercel, "text-delta")]
    public async Task ByteIT_parse_uploads_the_latest_document_and_projects_text_and_job_metadata(string route, string terminal)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "docs.example")
            {
                Assert.Equal("/example.pdf", request.Path);
                Assert.Empty(request.Headers);
                return Asset("application/pdf");
            }
            CheckByteIT(request);
            switch (request.Path)
            {
                case Jobs + "parse-jobs/":
                    Assert.Contains("example.pdf", request.RawBody);
                    Assert.Contains("localfile", request.RawBody);
                    Assert.Contains("native_diagnostic", request.RawBody);
                    Assert.DoesNotContain("forged-model", request.RawBody);
                    Assert.DoesNotContain("other-provider", request.RawBody);
                    return FixtureHost.Json("""{"parse_job":{"job_id":"parse-42"}}""");
                case Jobs + "parse-42/status/": return Done();
                case Jobs + "parse-42/": return FixtureHost.Json("""{"processing_status":"completed","future":{"pages":[1,null]}}""");
                case Jobs + "parse-42/result/": return new(HttpStatusCode.OK) { Content = new StringContent("# extracted text") };
                default: throw new InvalidOperationException(request.Path);
            }
        });
        var body = JsonNode.Parse(route switch
        {
            Chat => """{"messages":[{"role":"user","content":"earlier"},{"role":"user","content":[{"type":"file","file":{"filename":"example.pdf","file_data":"data:application/pdf;base64,AQID"}}]}]}""",
            Responses => """{"input":[{"role":"user","content":[{"type":"input_file","file_url":"https://docs.example/example.pdf"}]}]}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":[{"type":"document","title":"example.pdf","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}]}""",
            _ => """{"messages":[{"id":"u","role":"user","parts":[{"type":"file","filename":"example.pdf","mediaType":"application/pdf","url":"data:application/pdf;base64,AQID"}]}]}"""
        })!.AsObject();
        body["model"] = "byteit/parse";
        var options = JsonNode.Parse("""{"model":"forged-model","processing_options":{"native_diagnostic":[true,1]}}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["byteit"] = options, ["botverse"] = "other-provider" };
        else { body["byteit"] = options; body["stream"] = true; }
        using var response = await host.PostAsync(route, body.ToJsonString(), ByteIT, BotVerse);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("extracted text", wire);
        Assert.Contains(terminal, wire);
        Assert.Contains("parse-42", wire);
        Assert.Contains("pages", wire);
    }

    [Fact]
    public async Task ByteIT_preserves_extraction_JSON_without_echoing_connector_credentials()
    {
        await using var host = await Start(request =>
        {
            CheckByteIT(request);
            switch (request.Path)
            {
                case Jobs + "parse-jobs/":
                    Assert.Contains("input_connection_data", request.RawBody);
                    Assert.Contains("s3-secret-fixture", request.RawBody);
                    return FixtureHost.Json("""{"parse_job":{"job_id":"parsed"}}""");
                case Jobs + "parsed/status/": case Jobs + "extracted/status/": return Done();
                case Jobs + "parsed/": return FixtureHost.Json("""{"input_connection_data":{"unknown":"s3-secret-fixture"},"other":{"unexpected":"prefix s3-secret-fixture"},"pages":2}""");
                case Jobs + "extract-jobs/":
                    Assert.Contains((string?)request.Body!["parse_job_id"], new[] { "parsed", "earlier-job" });
                    Assert.Equal("object", (string?)request.Body["schema"]!["type"]);
                    Assert.Null(request.Body["input_connection_data"]);
                    return FixtureHost.Json("""{"extract_job":{"job_id":"extracted"}}""");
                case Jobs + "extracted/": return FixtureHost.Json("""{"unexpected":{"cost":{"usd":0.03}}}""");
                case Jobs + "extracted/result/": return FixtureHost.Json("""{"total":12,"future":[false]}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var s3 = await host.PostAsync(Responses, """
            {"model":"byteit/parse","input":"extract","text":{"format":{"type":"json_schema","name":"invoice","schema":{"type":"object"}}},
             "byteit":{"input_connector":"s3","input_connection_data":{"customCredential":"s3-secret-fixture"}}}
            """, ByteIT);
        var wire = await GatewayTests.Success(s3);
        Assert.DoesNotContain("s3-secret-fixture", wire);
        var job = JsonNode.Parse(wire)!["providerMetadata"]!["byteit"]!["jobs"]![0]!;
        Assert.Equal(12, (int?)job["structuredOutput"]!["total"]);
        Assert.Equal(2, (int?)job["parseJob"]!["pages"]);
        Assert.Equal(0.03m, (decimal?)job["job"]!["unexpected"]!["cost"]!["usd"]);

        var priorCalls = host.Requests.Count;
        using var existing = await host.PostAsync(Responses, """
            {"model":"byteit/extract","input":"extract","byteit":{"parse_job_id":"earlier-job","schema":{"type":"object"}}}
            """, ByteIT);
        await GatewayTests.Success(existing);
        Assert.Equal(Jobs + "extract-jobs/", host.Requests.ElementAt(priorCalls).Path);
    }

    [Fact]
    public async Task ByteIT_custom_batches_files_and_returns_ZIP_as_a_Vercel_file()
    {
        await using var host = await Start(request =>
        {
            CheckByteIT(request);
            switch (request.Path)
            {
                case Jobs + "custom-jobs/":
                    Assert.Contains("name=files", request.RawBody);
                    Assert.Contains("a.pdf", request.RawBody);
                    Assert.Contains("b.pdf", request.RawBody);
                    Assert.Contains("Summarize both", request.RawBody);
                    Assert.DoesNotContain("include_extras", request.RawBody);
                    return FixtureHost.Json("""{"custom_job":{"job_id":"zip"}}""");
                case Jobs + "zip/status/": return Done();
                case Jobs + "zip/": return FixtureHost.Json("""{"debug":{"future":true}}""");
                case Jobs + "zip/result/?include_extras=true":
                    var asset = Asset("application/zip");
                    asset.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = "docs.zip" };
                    return asset;
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"byteit/custom","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Summarize both"},
            {"type":"file","mediaType":"application/pdf","filename":"a.pdf","url":"data:application/pdf;base64,AQID"},
            {"type":"file","mediaType":"application/pdf","filename":"b.pdf","url":"data:application/pdf;base64,AQID"}]}],
            "providerMetadata":{"byteit":{"include_extras":true}}}
            """, ByteIT);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:application/zip;base64,AQID", wire);
        Assert.Contains("docs.zip", wire);
        Assert.Contains("debug", wire);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task ByteIT_classification_batches_as_separate_jobs_and_sanitizes_errors()
    {
        var submissions = 0;
        await using var host = await Start(request =>
        {
            CheckByteIT(request);
            if (request.Path == Jobs + "classification-jobs/")
            {
                var index = Interlocked.Increment(ref submissions);
                Assert.Contains("classes", request.RawBody);
                Assert.Contains("name=file", request.RawBody);
                return FixtureHost.Json($$$"""{"classification_job":{"job_id":"classification-{{{index}}}"}}""");
            }
            if (request.Path.EndsWith("classification-3/status/", StringComparison.Ordinal))
                return FixtureHost.Json("""{"processing_status":"failed","error":"byte-fixture private detail"}""");
            if (request.Path.EndsWith("/status/", StringComparison.Ordinal)) return Done();
            if (request.Path.EndsWith("/result/", StringComparison.Ordinal)) return FixtureHost.Json("""{"class":"invoice"}""");
            return FixtureHost.Json("""{"upstream":true}""");
        });
        const string body = """
            {"model":"byteit/classification","messages":[{"role":"user","content":[
             {"type":"file","file":{"filename":"a.pdf","file_data":"data:application/pdf;base64,AQID"}},
             {"type":"file","file":{"filename":"b.pdf","file_data":"data:application/pdf;base64,AQID"}}]}],"byteit":{"classes":["invoice"]}}
            """;
        using var response = await host.PostAsync(Chat, body, ByteIT);
        var jobs = (await Json(response))["providerMetadata"]!["byteit"]!["jobs"]!.AsArray();
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal("invoice", (string?)job!["structuredOutput"]!["class"]));
        using var failed = await host.PostAsync(Chat, body, ByteIT);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.DoesNotContain("byte-fixture", await failed.Content.ReadAsStringAsync());
        Assert.Equal(3, submissions);
    }

    [Theory]
    [InlineData(Chat, false, Chat, "future_response")]
    [InlineData(Chat, true, Chat, "[DONE]")]
    [InlineData(Responses, false, Responses, "future_response")]
    [InlineData(Responses, true, Responses, "response.completed")]
    [InlineData(Messages, true, Messages, "message_stop")]
    [InlineData(Vercel, true, Chat, "future_response")]
    public async Task EvoLinkAI_uses_native_text_protocols_and_preserves_wire_extensions(string route, bool stream, string upstream, string terminal)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.evolink.ai", request.Host);
            AssertBearer(request, Evo);
            if (request.Path == "/v1/models") return FixtureHost.Json("""{"data":[{"id":"vendor/Text","type":"language"}]}""");
            Assert.Equal(upstream, request.Path);
            Assert.Equal(stream, request.Stream);
            Assert.Equal("vendor/Text", (string?)request.Body!["model"]);
            Assert.True((bool?)request.Body["future"]!["flags"]![0]);
            Assert.Null(request.Body["evolinkai"]);
            Assert.False(request.Headers.ContainsKey("X-ByteIT-Key"));
            if (upstream == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request);
        });
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        request["model"] = "evolinkai/vendor/Text";
        var options = JsonNode.Parse("""{"model":"forged","future":{"flags":[true,2]}}""");
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["evolinkai"] = options };
        else { request["stream"] = stream; request["evolinkai"] = options; }
        using var response = await host.PostAsync(route, request.ToJsonString(), Evo, ByteIT, ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(terminal, wire);
    }

    [Fact]
    public async Task EvoLinkAI_image_edit_uploads_bytes_polls_and_delivers_without_auth()
    {
        await using var host = await Start(request =>
        {
            switch (request.Path)
            {
                case "/api/v1/files/upload/base64":
                    Assert.Equal("files-api.evolink.ai", request.Host);
                    AssertBearer(request, Evo);
                    Assert.Equal("data:image/png;base64,AQID", (string?)request.Body!["base64_data"]);
                    return FixtureHost.Json("""{"data":{"file_url":"https://media.example/upload.png"}}""");
                case "/v1/images/generations":
                    AssertBearer(request, Evo);
                    Assert.Equal("seedream-fixture", (string?)request.Body!["model"]);
                    Assert.Equal("edit", (string?)request.Body["prompt"]);
                    Assert.Equal("1:1", (string?)request.Body["size"]);
                    Assert.Equal("https://media.example/upload.png", (string?)request.Body["image_urls"]![0]);
                    Assert.Equal("https://media.example/mask.png", (string?)request.Body["mask_url"]);
                    Assert.Equal(4, (int?)request.Body["opaque"]!["quality"]![0]);
                    Assert.Null(request.Body["poll_max_attempts"]);
                    return FixtureHost.Json("""{"data":{"task_id":"img","status":"pending"},"queued":{"rank":5}}""");
                case "/v1/tasks/img":
                    AssertBearer(request, Evo);
                    return FixtureHost.Json("""{"data":{"status":"completed","results":[{"image_url":"https://media.example/result.webp"}],"upstream":{"price":7}}}""");
                case "/result.webp": Assert.Empty(request.Headers); return Asset("image/webp");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var response = await host.PostAsync("/api/images", """
            {"model":"evolinkai/seedream-fixture","prompt":"edit","aspectRatio":"1:1","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "mask":{"type":"url","url":"https://media.example/mask.png","mediaType":"image/png"},
             "providerOptions":{"evolinkai":{"opaque":{"quality":[4]},"model":"forged","image_urls":["ignored"],"poll_max_attempts":2}}}
            """, Evo, ByteIT);
        var result = await Json(response);
        Assert.Equal("data:image/webp;base64,AQID", (string?)result["images"]![0]);
        var metadata = result["providerMetadata"]!["evolinkai"]!;
        Assert.Equal(5, (int?)metadata["create"]!["queued"]!["rank"]);
        Assert.Equal(7, (int?)metadata["retrieve"]!["data"]!["upstream"]!["price"]);
    }

    [Fact]
    public async Task EvoLinkAI_Vercel_routes_listed_media_and_native_image_streams_are_terminal()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/UntypedSlug","type":"image"}]}"""),
            "/v1/images/generations" => FixtureHost.Json("""{"results":["data:image/png;base64,AQID"],"diagnostics":{"flag":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var native = await host.PostAsync("/v1/images/generations", """{"model":"evolinkai/vendor/UntypedSlug","prompt":"trees","stream":true}""", Evo);
        var image = await GatewayTests.Success(native);
        Assert.Contains("image_generation.completed", image);
        Assert.Contains("diagnostics", image);
        using var vercel = await host.PostAsync(Vercel, """
            {"model":"evolinkai/vendor/UntypedSlug","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"trees"}]}]}
            """, Evo);
        var wire = await GatewayTests.Success(vercel);
        Assert.Contains("AQID", wire);
        Assert.Contains("diagnostics", wire);
        Assert.DoesNotContain(host.Requests, request => request.Path == Chat);
    }

    [Fact]
    public async Task EvoLinkAI_speech_preserves_options_and_streams_buffered_audio()
    {
        await using var host = await Start(request =>
        {
            AssertBearer(request, Evo);
            if (request.Path == "/v1/tasks/tts") return FixtureHost.Json("""{"status":"completed","results":[{"audio_base64":"AQID"}],"future":[7]}""");
            Assert.Equal("/v1/audios/generations", request.Path);
            Assert.Equal("qwen3-tts-vd", (string?)request.Body!["model"]);
            Assert.Equal("Hello", (string?)request.Body["prompt"]);
            Assert.Equal("Ava", (string?)request.Body["voice"]);
            Assert.Equal("wav", (string?)request.Body["format"]);
            Assert.Equal("en", (string?)request.Body["language_type"]);
            Assert.True((bool?)request.Body["vendor"]!["flag"]);
            return FixtureHost.Json("""{"taskId":"tts","status":"processing"}""");
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"evolinkai/qwen3-tts-vd","text":"Hello","voice":"Ava","language":"en","outputFormat":"wav",
             "providerOptions":{"evolinkai":{"vendor":{"flag":true}}}}
            """, Evo);
        var result = await Json(speech);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal(7, (int?)result["providerMetadata"]!["evolinkai"]!["retrieve"]!["future"]![0]);
        using var streamed = await host.PostAsync("/v1/audio/speech", """
            {"model":"evolinkai/qwen3-tts-vd","input":"Hello","voice":"Ava","response_format":"wav","stream_format":"sse",
             "evolinkai":{"vendor":{"flag":true},"language_type":"en"}}
            """, Evo);
        var wire = await GatewayTests.Success(streamed);
        Assert.Contains("AQID", wire);
        Assert.Contains("speech.audio.done", wire);
    }

    [Fact]
    public async Task EvoLinkAI_video_operations_use_protected_references_and_preserve_pending_and_terminal_metadata()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example") { Assert.Empty(request.Headers); return Asset("video/mp4"); }
            AssertBearer(request, Evo);
            if (request.Path == "/v1/videos/generations")
            {
                Assert.Equal("vendor/video", (string?)request.Body!["model"]);
                Assert.Equal("Start", (string?)request.Body["prompt"]);
                Assert.Equal("720p", (string?)request.Body["quality"]);
                Assert.Equal(6, (int?)request.Body["duration"]);
                Assert.Equal("https://media.example/start.png", (string?)request.Body["image_start"]);
                Assert.Equal("https://media.example/end.png", (string?)request.Body["image_end"]);
                Assert.True((bool?)request.Body["future"]!["flag"]);
                return FixtureHost.Json("""{"id":"vid-42","status":"pending"}""");
            }
            Assert.Equal("/v1/tasks/vid-42", request.Path);
            return Interlocked.Increment(ref polls) == 1
                ? FixtureHost.Json("""{"status":"processing","progress":{"parts":[1]}}""")
                : FixtureHost.Json("""{"status":"completed","results":[{"video_url":"https://media.example/out.mp4"}],"future":["ok"]}""");
        });
        using var started = await host.PostAsync("/api/videos", """
            {"model":"evolinkai/vendor/video","prompt":"Start","resolution":"720p","duration":6,
             "image":{"type":"url","url":"https://media.example/start.png","mediaType":"image/png"},
             "frameImages":[{"frameType":"last_frame","image":{"type":"url","url":"https://media.example/end.png","mediaType":"image/png"}}],
             "providerOptions":{"evolinkai":{"prompt":"forged","future":{"flag":true}}}}
            """, Evo);
        var operation = (string)(await Json(started))["operation"]!;
        Assert.StartsWith("evolinkai/", operation);
        Assert.DoesNotContain("vid-42", operation);
        using var tampered = await host.GetAsync("/api/videos/evolinkai/vid-42", Evo);
        Assert.Equal(HttpStatusCode.NotFound, tampered.StatusCode);
        using var pending = await host.GetAsync("/api/videos/" + operation, Evo);
        Assert.Equal(1, (int?)(await Json(pending))["providerMetadata"]!["evolinkai"]!["retrieve"]!["progress"]!["parts"]![0]);
        using var complete = await host.GetAsync("/api/videos/" + operation, Evo);
        var result = await Json(complete);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("ok", (string?)result["providerMetadata"]!["evolinkai"]!["retrieve"]!["future"]![0]);
        Assert.Equal("evolinkai/vendor/video", (string?)result["response"]!["modelId"]);
    }

    [Fact]
    public async Task EvoLinkAI_limits_polling_and_does_not_treat_failed_jobs_as_success()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json("""{"task_id":"wait","status":"queued"}"""),
            "/v1/tasks/wait" => FixtureHost.Json("""{"status":"processing"}"""),
            "/v1/audios/generations" => FixtureHost.Json("""{"status":"failed","error":{"message":"Unavailable"},"results":["AQID"]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var timedOut = await host.PostAsync("/api/images", """
            {"model":"evolinkai/image","prompt":"Prompt","providerOptions":{"evolinkai":{"poll_max_attempts":1}}}
            """, Evo);
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        Assert.Single(host.Requests, request => request.Path == "/v1/tasks/wait");
        using var failed = await host.PostAsync("/api/speech", """{"model":"evolinkai/tts","text":"Speak"}""", Evo);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> fixture)
        => FixtureHost.StartAsync(fixture, configure: services => services.AddStreaikReferences(), botVerseByteITEvoLinkAI: true);
    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static void AssertBearer(FixtureHost.UpstreamRequest request, (string, string) credential)
        => Assert.Equal($"Bearer {credential.Item2}", request.Headers["Authorization"]);
    private static void CheckByteIT(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("byteit.ai", request.Host);
        Assert.Equal(ByteIT.Item2, request.Headers["X-API-Key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("X-BotVerse-Key"));
    }
    private static HttpResponseMessage Done() => FixtureHost.Json("""{"processing_status":"completed"}""");
    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }
    };
}
