using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class SpaceXSITogetherVideoTests
{
    private const string SpaceXModel = "spacexsi/grok-imagine-video";
    private const string TogetherModel = "together/minimax/video-01-director";
    private const string VideoRoute = "/api/videos";
    private static readonly (string, string) SpaceXKey = ("X-SpaceXSI-Key", "spacex-fixture");
    private static readonly (string, string) TogetherKey = ("X-Together-Key", "together-fixture");

    [Theory]
    [InlineData("spacexsi", SpaceXModel + "/extension", "api.x.ai", "/v1/videos/extensions", "/v1/videos/native-job", "grok-imagine-video", "video/mp4",
        """{"request_id":"native-job"}""", """{"status":"pending","progress":42}""",
        """{"status":"done","model":"grok-imagine-video","video":{"url":"https://cdn.example/clip.mp4?signature=secret","respect_moderation":true,"duration":6},"usage":{"cost_in_usd_ticks":420}}""")]
    [InlineData("together", TogetherModel, "api.together.ai", "/v2/videos", "/v2/videos/native-job", "minimax/video-01-director", "video/webm",
        """{"id":"native-job","status":"in_progress","estimated_done_at":1700000000}""", """{"status":"in_progress","id":"native-job"}""",
        """{"status":"completed","id":"native-job","outputs":{"video_url":"https://cdn.example/clip.webm?signature=secret","cost":42},"seconds":"6"}""")]
    public async Task Native_lifecycle_keeps_the_qualified_model_in_an_opaque_caller_bound_handle(string provider, string model, string upstream,
        string postPath, string getPath, string nativeModel, string mime, string submitted, string pending, string done)
    {
        var spaceX = provider == "spacexsi";
        var key = spaceX ? SpaceXKey : TogetherKey;
        var polls = 0;
        await using var host = await Start(request => request switch
        {
            { Host: "cdn.example", Method: "GET" } => Asset(request, mime),
            { Method: "POST" } when request.Host == upstream && request.Path == postPath => FixtureHost.Json(submitted),
            { Method: "GET" } when request.Host == upstream && request.Path == getPath => FixtureHost.Json(++polls == 1 ? pending : done),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = spaceX
            ? $$"""{"model":"{{model}}","prompt":"Continue the scene","duration":6,"inputReferences":[{"type":"url","url":"https://media.example/source.mp4"}]}"""
            : $$"""{"model":"{{model}}","prompt":"Create a scene","duration":6,"aspectRatio":"16:9","seed":3,"fps":24,"generateAudio":false} """;
        using var start = await host.PostAsync(VideoRoute, body, key);
        var started = await Read(start);
        var operation = (string)started["operation"]!;
        Assert.StartsWith(provider + "/", operation);
        Assert.DoesNotContain("native-job", operation);
        Assert.Equal(model, (string?)started["response"]!["modelId"]);
        var create = Assert.Single(host.Requests);
        Assert.Equal("Bearer " + key.Item2, create.Headers["Authorization"]);
        Assert.Equal(nativeModel, (string?)create.Body!["model"]);
        if (spaceX)
        {
            Assert.Equal(6, (int?)create.Body["duration"]);
            Assert.Equal("https://media.example/source.mp4", (string?)create.Body["video"]!["url"]);
        }
        else
        {
            Assert.Equal("6", (string?)create.Body["seconds"]);
            Assert.Equal("16:9", (string?)create.Body["ratio"]);
            Assert.Equal(24, (int?)create.Body["fps"]);
            Assert.False((bool?)create.Body["generate_audio"]);
            Assert.Equal(1700000000, (int?)started["providerMetadata"]![provider]!["estimated_done_at"]);
        }

        using var wrongKey = await host.GetAsync($"{VideoRoute}/{operation}", (key.Item1, "wrong-fixture"));
        using var tampered = await host.GetAsync($"{VideoRoute}/{operation}A", key);
        using var rawId = await host.GetAsync($"{VideoRoute}/{provider}/native-job", key);
        Assert.All(new[] { wrongKey, tampered, rawId }, response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
        Assert.Single(host.Requests);
        using var first = await host.GetAsync($"{VideoRoute}/{operation}", key);
        var waiting = await Read(first);
        Assert.Equal("pending", (string?)waiting["status"]);
        Assert.Equal(model, (string?)waiting["response"]!["modelId"]);
        using var second = await host.GetAsync($"{VideoRoute}/{operation}", key);
        var completed = await Read(second);
        Assert.Equal("completed", (string?)completed["status"]);
        Assert.Equal(model, (string?)completed["response"]!["modelId"]);
        Assert.Equal(mime, (string?)completed["videos"]![0]!["mediaType"]);
        Assert.Equal("AQID", (string?)completed["videos"]![0]!["data"]);
        Assert.DoesNotContain("signature=secret", completed.ToJsonString());
        var metadata = completed["providerMetadata"]![provider]!;
        Assert.Equal(spaceX ? 420 : 42, (int?)(spaceX ? metadata["usage"]!["cost_in_usd_ticks"] : metadata["outputs"]!["cost"]));
        if (spaceX)
        {
            Assert.Null(waiting["providerMetadata"]?["gateway"]);
            var cost = Assert.Single(completed["providerMetadata"]!["gateway"]!.AsObject());
            Assert.Equal("cost", cost.Key);
            Assert.Equal(0.000000042m, cost.Value!.GetValue<decimal>());
        }
        Assert.Equal(2, polls);
    }

    [Fact]
    public async Task SpaceX_generation_accepts_promptless_first_frame_and_preserves_native_options()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"request_id":"job"}"""));
        using var response = await host.PostAsync(VideoRoute, """
            {"model":"spacexsi/grok-imagine-video-1.5","duration":8,"resolution":"480p","aspectRatio":"16:9",
             "frameImages":[{"frameType":"first_frame","image":{"type":"file","mediaType":"image/png","data":"AQID"}}],
             "providerOptions":{"spacexsi":{"model":"ignored","seconds":"6","resolution":"720p","output":{"upload_url":"https://upload.example/asset?sig=private"},
               "keyframes":[{"image":{"file_id":"file-frame"},"timestamp_s":2.5}],"storage_options":{"filename":"clip.mp4","public_url":{"expires_after":300}}},
               "together":{"output_format":"WEBM"}}}
            """, SpaceXKey);
        await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/videos/generations", sent.Path);
        Assert.Equal("grok-imagine-video-1.5", (string?)sent.Body!["model"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body["image"]!["url"]);
        Assert.Equal("6", (string?)sent.Body["seconds"]);
        Assert.Equal("720p", (string?)sent.Body["resolution"]);
        Assert.Equal("16:9", (string?)sent.Body["aspect_ratio"]);
        Assert.Equal(2.5, (double?)sent.Body["keyframes"]![0]!["timestamp_s"]);
        Assert.Equal(300, (int?)sent.Body["storage_options"]!["public_url"]!["expires_after"]);
        Assert.Equal("https://upload.example/asset?sig=private", (string?)sent.Body["output"]!["upload_url"]);
        Assert.All(new[] { "prompt", "duration", "providerOptions", "output_format" }, field => Assert.False(sent.Body.AsObject().ContainsKey(field)));
    }

    [Theory]
    [InlineData(""" "inputReferences":[{"type":"file","mediaType":"video/mp4","data":"AQID"}] """, "url", "data:video/mp4;base64,AQID")]
    [InlineData(""" "providerOptions":{"spacexsi":{"video":{"file_id":"file-original"}}} """, "file_id", "file-original")]
    public async Task SpaceX_video_input_selects_edit_without_changing_the_model(string input, string field, string value)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"request_id":"job"}"""));
        using var response = await host.PostAsync(VideoRoute, $$"""{"model":"{{SpaceXModel}}","prompt":"Add a tree","duration":6,{{input}}}""", SpaceXKey);
        await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/videos/edits", sent.Path);
        Assert.Equal("grok-imagine-video", (string?)sent.Body!["model"]);
        Assert.Equal(value, (string?)sent.Body["video"]![field]);
        Assert.False(sent.Body.AsObject().ContainsKey("duration"));
    }

    [Theory]
    [InlineData(SpaceXModel + "/extension", """ "prompt":"Continue" """)]
    [InlineData(SpaceXModel, """ "prompt":"Edit","inputReferences":[{"type":"url","url":"https://media.example/a.mp4"},{"type":"url","url":"https://media.example/b.mp4"}] """)]
    public async Task SpaceX_rejects_missing_or_ambiguous_source_video_before_submission(string model, string args)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(VideoRoute, $$"""{"model":"{{model}}",{{args}}}""", SpaceXKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Together_merges_native_media_with_hosted_inputs_and_preserves_documented_native_shapes()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"job"}"""));
        using var response = await host.PostAsync(VideoRoute, """
            {"model":"together/vendor/native-model","duration":8,"image":{"type":"url","url":"https://img.example/start.png"},
             "frameImages":[{"frameType":"last_frame","image":{"type":"url","url":"https://img.example/end.png"}}],
             "inputReferences":[{"type":"url","url":"https://img.example/style.webp"},{"type":"url","url":"https://media.example/ref.mp4"}],
             "providerOptions":{"together":{"seconds":"5","output_format":"WEBM","negative_prompt":"noise",
               "media":{"source_video":{"video":"https://media.example/source.mp4"},"audio_inputs":["https://media.example/a.wav",{"audio":"https://media.example/b.wav"}],"future":true}}}}
            """, TogetherKey);
        await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.together.ai", "/v2/videos"), (sent.Host, sent.Path));
        Assert.Equal("vendor/native-model", (string?)sent.Body!["model"]);
        Assert.Equal("5", (string?)sent.Body["seconds"]);
        Assert.Equal("WEBM", (string?)sent.Body["output_format"]);
        Assert.Equal("noise", (string?)sent.Body["negative_prompt"]);
        Assert.Null(sent.Body["prompt"]);
        var media = sent.Body["media"]!;
        Assert.Equal("https://img.example/start.png", (string?)media["frame_images"]![0]!["input_image"]);
        Assert.Equal("last", (string?)media["frame_images"]![1]!["frame"]);
        Assert.Equal("https://img.example/style.webp", (string?)media["reference_images"]![0]);
        Assert.Equal("https://media.example/ref.mp4", (string?)media["reference_videos"]![0]!["video"]);
        Assert.Equal("https://media.example/source.mp4", (string?)media["source_video"]!["video"]);
        Assert.Equal("https://media.example/b.wav", (string?)media["audio_inputs"]![1]!["audio"]);
        Assert.True((bool?)media["future"]);
    }

    [Theory]
    [InlineData(true, """{"status":"done","video":{"respect_moderation":false,"url":"https://cdn.example/blocked.mp4"}}""", "moderation")]
    [InlineData(true, """{"status":"failed","error":{"code":"invalid_argument","message":"Source rejected"}}""", "Source rejected")]
    [InlineData(false, """{"status":"failed","error":{"code":"invalid","message":"Source rejected"}}""", "Source rejected")]
    [InlineData(false, """{"status":"completed"}""", "without a playable video URL")]
    public async Task Terminal_errors_do_not_download_assets(bool spaceX, string nativeResult, string message)
    {
        await using var host = await Start(request => request.Method == "POST"
            ? FixtureHost.Json(spaceX ? """{"request_id":"job"}""" : """{"id":"job"}""") : FixtureHost.Json(nativeResult));
        var key = spaceX ? SpaceXKey : TogetherKey;
        using var start = await host.PostAsync(VideoRoute, $$"""{"model":"{{(spaceX ? SpaceXModel : TogetherModel)}}","prompt":"Video"}""", key);
        var started = await Read(start);
        using var status = await host.GetAsync($"{VideoRoute}/{(string?)started["operation"]}", key);
        var result = await Read(status);
        Assert.Equal("error", (string?)result["status"]);
        Assert.Contains(message, (string?)result["error"]);
        Assert.DoesNotContain("blocked.mp4", result.ToJsonString());
        Assert.DoesNotContain(host.Requests, request => request.Host == "cdn.example");
    }

    [Fact]
    public async Task SpaceX_chat_routes_a_typed_attachment_to_edit_and_reads_private_stored_video_on_the_provider_origin()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.x.ai", "/v1/videos/edits") => FixtureHost.Json("""{"request_id":"job"}"""),
            ("api.x.ai", "/v1/videos/job") => FixtureHost.Json("""
                {"status":"done","video":{"respect_moderation":true,"file_output":{"file_id":"file-stored","filename":"clip.mp4"}},"usage":{"cost_in_nano_usd":250000000}}
                """),
            ("api.x.ai", "/v1/files/file-stored/content") when request.Headers["Authorization"] == "Bearer spacex-fixture"
                => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"spacexsi/grok-imagine-video","messages":[{"id":"input","role":"user","parts":[{"type":"text","text":"Edit it"},
              {"type":"file","mediaType":"video/mp4","url":"data:video/mp4;base64,AQID"}]}],
             "providerMetadata":{"spacexsi":{"storage_options":{"filename":"clip.mp4"}}}}
            """, SpaceXKey);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("\"blob\":\"AQID\"", stream);
        Assert.Contains("file-stored", stream);
        var finish = GatewayTests.Part(stream, "finish")["messageMetadata"]!;
        Assert.Equal(0.25m, finish["providerMetadata"]!["gateway"]!["cost"]!.GetValue<decimal>());
        Assert.Null(finish["providerMetadata"]!["gateway"]!["currency"]);
        Assert.Null(finish["usage"]?["totalTokens"]);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("data:video/mp4;base64,AQID", (string?)create.Body!["video"]!["url"]);
        Assert.Equal("clip.mp4", (string?)create.Body["storage_options"]!["filename"]);
    }

    [Theory]
    [InlineData(true, "request_id")]
    [InlineData(false, "id")]
    public async Task Malformed_native_job_id_is_not_issued_as_an_operation(bool spaceX, string field)
    {
        await using var host = await Start(_ => FixtureHost.Json($$"""{"{{field}}":"../unexpected"}"""));
        using var response = await host.PostAsync(VideoRoute, $$"""{"model":"{{(spaceX ? SpaceXModel : TogetherModel)}}","prompt":"Video"}""", spaceX ? SpaceXKey : TogetherKey);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("\"operation\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Discovery_lists_the_extension_and_routes_opaque_together_video_models_to_provider_executed_chat()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.x.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"grok-4"},{"id":"grok-imagine-video"}]}"""),
            ("api.together.ai", "/v1/models") => FixtureHost.Json("""[{"id":"project/opaque","type":"video"}]"""),
            ("api.together.ai", "/v2/videos") => FixtureHost.Json("""{"id":"job"}"""),
            ("api.together.ai", "/v2/videos/job") => FixtureHost.Json("""{"status":"completed","outputs":{"video_url":"https://cdn.example/clip.mp4","cost":1}}"""),
            ("cdn.example", "/clip.mp4") => Asset(request, "video/mp4"),
            _ => FixtureHost.Reply(request)
        });
        using var modelList = await host.GetAsync("/v1/models", SpaceXKey, TogetherKey);
        var models = (await Read(modelList))["data"]!.AsArray();
        Assert.Equal("video", (string?)Assert.Single(models, item => (string?)item?["id"] == SpaceXModel + "/extension")!["type"]);
        Assert.Equal("video", (string?)Assert.Single(models, item => (string?)item?["id"] == SpaceXModel)!["type"]);
        Assert.Equal("video", (string?)Assert.Single(models, item => (string?)item?["id"] == "together/project/opaque")!["type"]);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"together/project/opaque","messages":[{"id":"input","role":"user","parts":[{"type":"text","text":"Move"}]}],
             "providerMetadata":{"together":{"seconds":"6"}}}
            """, TogetherKey);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("generate_video", stream);
        Assert.Contains("\"providerExecuted\":true", stream);
        Assert.Contains("\"mimeType\":\"video/mp4\"", stream);
        Assert.Contains("\"blob\":\"AQID\"", stream);
        Assert.DoesNotContain("together/job", stream);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("project/opaque", (string?)create.Body!["model"]);
        Assert.Equal("6", (string?)create.Body["seconds"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> fixture)
        => FixtureHost.StartAsync(fixture, configure: services => services.AddStreaikReferences(), compatibleChat: true, liveProviders: true,
            additionalHttpClients: ["together-video-assets", "spacexsi-video-assets"]);

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("X-Together-Key"));
        Assert.False(request.Headers.ContainsKey("X-SpaceXSI-Key"));
        var body = new ByteArrayContent([1, 2, 3]);
        body.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new(HttpStatusCode.OK) { Content = body };
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
