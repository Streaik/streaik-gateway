using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class VerdaVocalStackZebracatTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private static readonly (string, string) Verda = ("X-Verda-Key", "verda-fixture");
    private static readonly (string, string) VocalStack = ("X-VocalStack-Key", "vocal-fixture");
    private static readonly (string, string) Zebracat = ("X-Zebracat-Key", "zebra-fixture");

    [Fact]
    public async Task Model_listing_qualifies_dynamic_and_static_models_once()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("inference.verda.com", "/v1/models"), (request.Host, request.Path));
            Assert.Equal("Bearer verda-fixture", request.Headers["Authorization"]);
            return Json("""{"data":[{"id":"verda/vendor/model","name":"Native model","context_window":32768},{"id":"other"}]}""");
        });
        using var reply = await host.GetAsync("/v1/models", Verda, Zebracat);
        var ids = (await Body(reply))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("language", (string?)ids["verda/vendor/model"]!["type"]);
        Assert.Equal(32768, (int?)ids["verda/vendor/model"]!["context_window"]);
        Assert.Contains("verda/other", ids.Keys);
        Assert.Equal("image", (string?)ids["zebracat/generate-image"]!["type"]);
        Assert.Equal("video", (string?)ids["zebracat/blog"]!["type"]);
        Assert.Equal(5, ids.Keys.Count(id => id.StartsWith("zebracat/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Verda_keeps_native_options_on_native_and_translated_routes(string route, bool stream)
    {
        await using var host = await Start(Reply);
        var request = GatewayTests.Request(route, "verda/vendor/model", stream);
        var options = JsonNode.Parse("""{"future":{"items":[0,false,null]},"model":"wrong","stream":false} """);
        if (route == Web) request["providerMetadata"] = new JsonObject { ["verda"] = options };
        else request["verda"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Verda, ("X-VocalStack-Key", "not-for-verda"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal(("inference.verda.com", route == Responses ? Responses : Chat), (sent.Host, sent.Path));
        Assert.Equal("Bearer verda-fixture", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-VocalStack-Key"));
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["future"]!["items"]!.ToJsonString());
        Assert.Null(sent.Body["verda"]);
        Assert.Equal(stream, sent.Stream);
        if (sent.Stream && sent.Path == Chat) Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
    }

    [Fact]
    public async Task VocalStack_uploads_then_polls_and_preserves_full_transcript_metadata()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path.EndsWith("/job", StringComparison.Ordinal) && Interlocked.Increment(ref polls) == 1
            ? Json("""{"state":"processing"}""") : VocalReply(request));
        using var reply = await host.PostAsync("/api/transcriptions", """
            {"model":"vocalstack/transcribe","audio":"AQID","mediaType":"audio/wav",
              "providerOptions":{"vocalstack":{"settings":{"spokenLanguage":"en","diarize":true},"future":{"items":[0,false,null]}},"other":{"ignore":true}}}
            """, VocalStack);
        var body = await Body(reply);
        Assert.Equal("First sentence", (string?)body["text"]);
        Assert.Equal("en", (string?)body["language"]);
        Assert.Equal(0.25, (double?)body["segments"]![0]!["startSecond"]);
        Assert.Equal("[0,false,null]", body["providerMetadata"]!["vocalstack"]!["job"]!["trace"]!.ToJsonString());
        Assert.Equal("speaker-a", (string?)body["providerMetadata"]!["vocalstack"]!["transcript"]!["sentences"]![0]!["speaker"]);
        Assert.Equal(2, polls);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.True(Guid.TryParse(create.Headers["Idempotency-Key"], out _));
        Assert.Contains("name=file", create.RawBody);
        Assert.Contains("name=options", create.RawBody);
        Assert.Contains("\"items\":[0,false,null]", create.RawBody);
        Assert.DoesNotContain("ignore", create.RawBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VocalStack_supports_OpenAI_batch_and_buffered_streams(bool stream)
    {
        await using var host = await Start(VocalReply);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("vocalstack/transcribe"), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("""{"vocalstack":{"settings":{"diarize":true},"future":[false,null]}}"""), "providerOptions");
        form.Add(Bytes("audio/wav"), "file", "voice.wav");
        if (stream) form.Add(new StringContent("true"), "stream");
        else form.Add(new StringContent("verbose_json"), "response_format");

        using var reply = await host.PostFormAsync("/v1/audio/transcriptions", form, VocalStack);
        if (stream)
        {
            var wire = await GatewayTests.Success(reply);
            Assert.Equal("text/event-stream", reply.Content.Headers.ContentType?.MediaType);
            Assert.Contains("transcript.text.delta", wire);
            Assert.Contains("transcript.text.done", wire);
        }
        else Assert.Equal(1.25, (double?)(await Body(reply))["segments"]![0]!["end"]);
        var submitted = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Contains("\"spokenLanguage\":\"en\"", submitted.RawBody);
        Assert.Contains("\"future\":[false,null]", submitted.RawBody);
    }

    [Fact]
    public async Task VocalStack_does_not_fetch_a_transcript_after_job_failure()
    {
        await using var host = await Start(request => request.Path.EndsWith("/job", StringComparison.Ordinal)
            ? Json("""{"state":"failed","error":"Audio could not be decoded"}""") : VocalReply(request));
        using var reply = await host.PostAsync("/api/transcriptions", """
            {"model":"vocalstack/transcribe","audio":"AQID","mediaType":"audio/wav"}
            """, VocalStack);
        Assert.Equal(HttpStatusCode.BadGateway, reply.StatusCode);
        Assert.Equal(2, host.Requests.Count);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/transcript", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Zebracat_script_generation_uses_the_latest_text_and_preserves_raw_metadata(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            AssertZebracat(request, "/v1/script_generator");
            Assert.NotEqual("wrong", (string?)request.Body!["idea"]);
            Assert.Equal("[0,false,null]", request.Body["future"]!.ToJsonString());
            return Json("""{"script":"A short script","native_trace":{"items":[1,false,null]}}""");
        });
        var request = GatewayTests.Request(route, "zebracat/script-generator", stream);
        var options = JsonNode.Parse("""{"idea":"wrong","future":[0,false,null]}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { ["zebracat"] = options };
        else request["zebracat"] = options;
        using var reply = await host.PostAsync(route, request.ToJsonString(), Zebracat);
        var wire = await GatewayTests.Success(reply);
        Assert.Contains("A short script", wire);
        Assert.Contains("native_trace", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Zebracat_images_accept_URL_references_and_stream_a_completed_image()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com") return Asset(request, "image/webp");
            AssertZebracat(request, "/v1/generate_image");
            Assert.Equal("Paint a forest", (string?)request.Body!["prompt"]);
            Assert.Equal(640, (int?)request.Body["width"]);
            Assert.Equal(480, (int?)request.Body["height"]);
            Assert.Equal("[false,null]", request.Body["future"]!.ToJsonString());
            Assert.Equal("https://images.example.com/source.png", (string?)request.Body["images"]![0]);
            return Json("""{"src":"https://cdn.example.com/output.webp?signature=private","trace":{"payload":[true,null],"X-API-KEY":"zebra-fixture"}}""");
        });
        using var sdk = await host.PostAsync("/api/images", """
            {"model":"zebracat/generate-image","prompt":"Paint a forest","size":"640x480",
             "files":[{"type":"url","url":"https://images.example.com/source.png","mediaType":"image/png"}],
             "providerOptions":{"zebracat":{"future":[false,null]}}}
            """, Zebracat);
        var result = await Body(sdk);
        Assert.Equal("[true,null]", result["providerMetadata"]!["zebracat"]!["trace"]!["payload"]!.ToJsonString());
        Assert.DoesNotContain("zebra-fixture", result.ToJsonString());
        Assert.DoesNotContain("signature=private", result.ToJsonString());
        using var native = await host.PostAsync("/v1/images/generations", """
            {"model":"zebracat/generate-image","prompt":"Paint a forest","stream":true,"size":"640x480",
             "zebracat":{"images":["https://images.example.com/source.png"],"future":[false,null]}}
            """, Zebracat);
        var wire = await GatewayTests.Success(native);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("trace", wire);
    }

    [Theory]
    [InlineData("idea", "idea")]
    [InlineData("script", "script")]
    [InlineData("blog", "url")]
    public async Task Zebracat_video_jobs_support_all_input_modes_and_keep_status_metadata(string model, string promptField)
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com") return Asset(request, "video/mp4");
            if (request.Method == "POST")
            {
                AssertZebracat(request, $"/v1/video/{model}");
                Assert.Equal("https://example.com/story", (string?)request.Body![promptField]);
                Assert.Equal("vertical", (string?)request.Body["aspect_ratio"]);
                Assert.Equal(5, (int?)request.Body["duration"]);
                Assert.True((bool?)request.Body["should_render"]);
                Assert.Equal("[false,null]", request.Body["future"]!.ToJsonString());
                return Json("""{"task_id":"job+42","trace":{"queued":true}}""");
            }
            AssertZebracat(request, "/v1/video/status?task_id=job%2B42");
            return Interlocked.Increment(ref polls) switch
            {
                1 => Json("""{"status":"rendering","trace":{"progress":50}}"""),
                2 => Json("""{"status":"completed","video_url":"https://cdn.example.com/output.mp4","trace":{"progress":100}}"""),
                _ => Json("""{"status":"render_failed","error":"Render failed"}""")
            };
        });
        using var created = await host.PostAsync("/api/videos", $$"""
            {"model":"zebracat/{{model}}","prompt":"https://example.com/story","duration":5,"aspectRatio":"9:16",
             "providerOptions":{"zebracat":{"language":"en","{{promptField}}":"wrong","future":[false,null]} } }
            """, Zebracat);
        var operation = (string)(await Body(created))["operation"]!;
        using var pending = await host.GetAsync($"/api/videos/{operation}", Zebracat);
        Assert.Equal(50, (int?)(await Body(pending))["providerMetadata"]!["zebracat"]!["trace"]!["progress"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Zebracat);
        Assert.Equal("AQID", (string?)(await Body(completed))["videos"]![0]!["data"]);
        using var failed = await host.GetAsync($"/api/videos/{operation}", Zebracat);
        Assert.Contains("Render failed", await GatewayTests.Success(failed));
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> reply)
        => StartAsync(reply, configure: services => services.AddStreaikReferences(), verdaVocalStackZebracat: true);

    private static HttpResponseMessage VocalReply(UpstreamRequest request)
    {
        Assert.Equal("api.vocalstack.com", request.Host);
        Assert.Equal("Bearer vocal-fixture", request.Headers["Authorization"]);
        return request.Path switch
        {
            "/v1/transcriptions" => Json("""{"job":{"recordingId":"rec-1"}}"""),
            "/v1/recordings/rec-1/job" => Json("""{"state":"done","trace":[0,false,null]}"""),
            "/v1/recordings/rec-1/transcript" => Json("""{"spokenLanguage":"en","duration":1.5,"sentences":[{"text":"First sentence","start":0.25,"end":1.25,"speaker":"speaker-a"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        };
    }

    private static void AssertZebracat(UpstreamRequest request, string path)
    {
        Assert.Equal(("api.zebracat.ai", path), (request.Host, request.Path));
        Assert.Equal("zebra-fixture", request.Headers["X-API-KEY"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
    }

    private static ByteArrayContent Bytes(string mime) => new([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } };

    private static HttpResponseMessage Asset(UpstreamRequest request, string mime)
    {
        Assert.Equal("GET", request.Method);
        Assert.False(request.Headers.ContainsKey("X-API-KEY"));
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return new(HttpStatusCode.OK) { Content = Bytes(mime) };
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
