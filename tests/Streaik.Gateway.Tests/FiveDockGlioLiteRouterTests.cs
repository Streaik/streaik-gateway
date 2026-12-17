using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class FiveDockGlioLiteRouterTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Jobs = "/v1/jobs", Job = Jobs + "/job-1", Base64 = "AQID", Image = "data:image/png;base64," + Base64;
    private const string Future = """{"flags":[1,null,false,{"details":[]}]}""";
    private const string GlioModels = """{"models":[{"id":"vendor/Model","type":"text"},{"id":"art","type":"image"},{"id":"suno-v4","type":"audio"},{"id":"movie","type":"video"}]}""";

    [Fact]
    public async Task Catalog_preserves_native_model_ids_types_and_catalog_authentication()
    {
        await using var host = await Start(TextReply);
        using var response = await host.GetAsync("/v1/models", Key("fivedock"), Key("glio"), Key("literouter"));
        var catalog = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)catalog["fivedock/vendor/Model"]!["type"]);
        Assert.Equal("language", (string?)catalog["literouter/vendor/Model"]!["type"]);
        Assert.Equal("image", (string?)catalog["literouter/vendor/art"]!["type"]);
        Assert.Equal("speech", (string?)catalog["glio/suno-v4"]!["type"]);
        Assert.Equal("video", (string?)catalog["glio/movie"]!["type"]);
        var requests = host.Requests.ToDictionary(r => r.Host);
        Assert.Equal("Bearer fivedock-fixture", requests["api.5dock.com"].Headers["Authorization"]);
        Assert.Equal("Bearer literouter-fixture", requests["api.literouter.com"].Headers["Authorization"]);
        Assert.False(requests["api.glio.io"].Headers.ContainsKey("Authorization"));
        Assert.Equal("/v1/models/", requests["api.glio.io"].Path);
    }

    [Theory]
    [InlineData("fivedock", Chat, false, Chat)]
    [InlineData("fivedock", Responses, true, Chat)]
    [InlineData("fivedock", Messages, false, Chat)]
    [InlineData("fivedock", Vercel, true, Chat)]
    [InlineData("glio", Chat, true, Chat)]
    [InlineData("glio", Responses, false, Chat)]
    [InlineData("glio", Messages, true, Chat)]
    [InlineData("glio", Vercel, true, Chat)]
    [InlineData("literouter", Chat, true, Chat)]
    [InlineData("literouter", Responses, false, Responses)]
    [InlineData("literouter", Responses, true, Responses)]
    [InlineData("literouter", Messages, false, Messages)]
    [InlineData("literouter", Messages, true, Messages)]
    [InlineData("literouter", Vercel, true, Chat)]
    public async Task Text_uses_native_or_bridged_routes_without_losing_scoped_options(string provider, string ingress, bool stream, string upstream)
    {
        await using var host = await Start(TextReply);
        var request = GatewayTests.Request(ingress, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"future_request":{{Future}},"model":"override","authorization":"forged"}""");
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(ingress, request.ToJsonString(), Key(provider), Key("unrelated"), ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress == upstream && (!stream || upstream != Messages)) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["future_request"]));
        Assert.False(sent.Body.AsObject().ContainsKey(provider));
        Assert.Null(sent.Body["authorization"]);
        Assert.Equal($"Bearer {Key(provider).Item2}", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(Key("unrelated").Item1));
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiteRouter_returns_inline_JPEG_and_retains_native_options(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("image.literouter.com", request.Host);
            Assert.Equal("/generate", request.Path);
            Assert.Equal("Bearer literouter-fixture", request.Headers["Authorization"]);
            var result = Bytes("image/jpeg");
            result.Headers.Add("x-request-id", "image-request");
            return result;
        });
        var request = JsonNode.Parse($$$$$"""{"model":"literouter/vendor/art","prompt":"sky","size":"512x768","seed":9,"providerOptions":{"literouter":{"future":{{{{{Future}}}}},"model":"wrong","width":999}}}""")!;
        request["stream"] = stream;
        using var response = await host.PostAsync("/v1/images/generations", request.ToJsonString(), Key("literouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(Base64, wire);
        Assert.Contains("image-request", wire);
        if (stream) Assert.Contains("image_generation.completed", wire);
        else Assert.Equal("jpeg", (string?)JsonNode.Parse(wire)!["output_format"]);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("vendor/art", (string?)sent["model"]);
        Assert.Equal(512, (int?)sent["width"]);
        Assert.Equal(768, (int?)sent["height"]);
        Assert.Equal(9, (int?)sent["seed"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent["future"]));
        Assert.Null(sent["stream"]);
    }

    [Fact]
    public async Task Glio_sdk_generation_preserves_job_options_and_raw_result_without_signed_URLs_or_api_keys()
    {
        await using var host = await Start(request => JobReply(request, "image/png", "/out.png"));
        using var response = await host.PostAsync("/api/images", $$$$$"""
            {"model":"glio/art","prompt":"sky","size":"512x512","seed":19,"providerOptions":{"glio":{"priority":"high","model":"wrong",
              "params":{"future":{{{{{Future}}}}},"prompt":"wrong"}},"other":{"leak":true}}}
            """, Key("glio"));
        var body = await Body(response);
        Assert.Equal(Image, (string?)body["images"]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), body["providerMetadata"]!["glio"]!["result"]!["future"]));
        Assert.DoesNotContain("signed-secret", body.ToJsonString());
        Assert.DoesNotContain("glio-fixture", body.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Method == "POST").Body!;
        Assert.Equal("art", (string?)sent["model"]);
        Assert.Equal("generate", (string?)sent["action"]);
        Assert.Equal("high", (string?)sent["priority"]);
        Assert.Equal("sky", (string?)sent["params"]!["prompt"]);
        Assert.Equal(19, (int?)sent["params"]!["seed"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent["params"]!["future"]));
        Assert.Null(sent["other"]);
        Assert.Equal(new[] { "POST", "GET", "GET", "DELETE" }, host.Requests.Select(x => x.Method).ToArray());
    }

    [Fact]
    public async Task Glio_multipart_edit_shapes_images_and_mask_and_emits_completed_event()
    {
        await using var host = await Start(request => JobReply(request, "image/png", "/out.png"));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("glio/art"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$$$"""{"params":{"future":{{{{Future}}}}}}"""), "glio");
        form.Add(MediaContent("image/png"), "image", "image.png");
        form.Add(MediaContent("image/png"), "mask", "mask.png");
        using var response = await host.PostFormAsync("/v1/images/edits", form, Key("glio"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains(Base64, wire);
        var body = Assert.Single(host.Requests, request => request.Method == "POST").Body!;
        Assert.Equal("modify", (string?)body["action"]);
        Assert.Equal(Image, (string?)body["params"]!["images"]![0]);
        Assert.Equal(Image, (string?)body["params"]!["mask"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), body["params"]!["future"]));
    }

    [Fact]
    public async Task Glio_stream_returns_a_completed_event_for_every_image()
    {
        await using var host = await Start(request => request.Method == "GET" && request.Path == Job
            ? FixtureHost.Json("""{"status":"completed","result":["https://media.glio.test/out.png?sig=signed-secret","https://media.glio.test/out2.png?sig=signed-secret"]}""")
            : JobReply(request, "image/png", request.Path.StartsWith("/out2.png", StringComparison.Ordinal) ? "/out2.png" : "/out.png"));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"glio/art","prompt":"sky","n":2,"stream":true}""", Key("glio"));
        var wire = await GatewayTests.Success(response);
        Assert.Equal(2, wire.Split('\n').Count(line => line == "event: image_generation.completed"));
        Assert.Equal(2, (int?)Assert.Single(host.Requests, request => request.Method == "POST").Body!["params"]!["n"]);
    }

    [Theory]
    [InlineData("glio", "art", "image/png", "https://media.glio.test")]
    [InlineData("glio", "suno-v4", "audio/mpeg", "https://media.glio.test")]
    [InlineData("literouter", "vendor/art", "image/jpeg", "https://image.literouter.com")]
    public async Task Vercel_uses_the_listed_media_model_capability(string provider, string model, string mime, string mediaOrigin)
    {
        var mediaHost = new Uri(mediaOrigin).Host;
        var outputPath = mime == "audio/mpeg" ? "/out.mp3" : "/out.png";
        await using var host = await Start(request => request.Path is "/v1/models" or "/v1/models/" ? TextReply(request)
            : request.Host == "image.literouter.com" && request.Path == "/generate" ? Bytes(mime) : JobReply(request, mime, outputPath));
        var payload = GatewayTests.Request(Vercel, $"{provider}/{model}", stream: true);
        payload["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse("""{"priority":"high","params":{"future":1}}""") };
        using var response = await host.PostAsync(Vercel, payload.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(Base64, wire);
        Assert.Contains(host.Requests, call => call.Host == mediaHost);
        var sent = Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Equal(provider == "glio" ? Jobs : "/generate", sent.Path);
        if (provider == "glio")
        {
            Assert.Equal("high", (string?)sent.Body!["priority"]);
            Assert.Equal(1, (int?)sent.Body["params"]!["future"]);
        }
    }

    [Fact]
    public async Task Glio_speech_supports_buffered_Suno_and_OpenAI_SSE()
    {
        await using var host = await Start(request => JobReply(request, "audio/mpeg", "/out.mp3"));
        using var suno = await host.PostAsync("/api/speech", $$$$$"""
            {"model":"glio/suno-v4","text":"make a song","voice":"ignored","speed":1.1,
             "providerOptions":{"glio":{"priority":"high","params":{"style":{{{{{Future}}}}}}}}}
            """, Key("glio"));
        var body = await Body(suno);
        Assert.Equal(Base64, (string?)body["audio"]!["base64"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), body["providerMetadata"]!["glio"]!["result"]!["future"]));
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"glio/tts","input":"read this","voice":"native-voice","stream_format":"sse"}
            """, Key("glio"));
        var wire = await GatewayTests.Success(speech);
        Assert.Contains(Base64, wire);
        Assert.Contains("speech.audio.done", wire);
        var calls = host.Requests.Where(request => request.Method == "POST").Select(request => request.Body!).ToArray();
        Assert.Equal("high", (string?)calls[0]["priority"]);
        Assert.Null(calls[0]["params"]!["voice"]);
        Assert.Null(calls[0]["params"]!["speed"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), calls[0]["params"]!["style"]));
        Assert.Equal("native-voice", (string?)calls[1]["params"]!["voice"]);
        Assert.Null(calls[1]["params"]!["stream_format"]);
    }

    [Fact]
    public async Task Glio_video_preserves_frame_references_and_moves_from_pending_to_completed()
    {
        int polls = 0;
        await using var host = await Start(request => request.Method == "GET" && request.Path == Job && Interlocked.Increment(ref polls) == 1
            ? FixtureHost.Json("""{"status":"processing","progress":0.4}""") : JobReply(request, "video/mp4", "/out.mp4"));
        using var created = await host.PostAsync("/api/videos", $$$$$"""
            {"model":"glio/movie","prompt":"animate","duration":4,"frameImages":[{"frameType":"first_frame","image":{"type":"file","mediaType":"image/png","data":"{{{{{Base64}}}}}"}}],
             "providerOptions":{"glio":{"priority":3,"params":{"future":{{{{{Future}}}}}}}}}
            """, Key("glio"));
        var start = await Body(created);
        var operation = (string)start["operation"]!;
        Assert.StartsWith("glio/", operation);
        var status = $"/api/videos/{operation}";
        using var denied = await host.GetAsync(status, (Key("glio").Item1, "different-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var pending = await host.GetAsync(status, Key("glio"));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var complete = await host.GetAsync(status, Key("glio"));
        var done = await Body(complete);
        Assert.Equal("completed", (string?)done["status"]);
        Assert.Equal(Base64, (string?)done["videos"]![0]!["data"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), done["providerMetadata"]!["glio"]!["status"]!["future"]));
        Assert.DoesNotContain("signed-secret", done.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Method == "POST").Body!;
        Assert.Equal(3, (int?)sent["priority"]);
        Assert.Equal(4, (int?)sent["params"]!["duration"]);
        Assert.Equal(Image, (string?)sent["params"]!["frame_images"]![0]!["image"]);
        Assert.Equal("first_frame", (string?)sent["params"]!["frame_images"]![0]!["frame_type"]);
        Assert.Single(host.Requests, request => request.Method == "DELETE");
    }

    [Fact]
    public async Task Glio_failed_jobs_are_cleaned_up_without_downloads()
    {
        await using var host = await Start(request => request.Method == "GET" && request.Path == Job
            ? FixtureHost.Json("""{"status":"failed","error":{"message":"upstream glio-fixture"}}""") : JobReply(request, "image/png", "/out.png"));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"glio/art","prompt":"sky"}""", Key("glio"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("glio-fixture", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(host.Requests, request => request.Host != "api.glio.io");
        Assert.Single(host.Requests, request => request.Method == "DELETE");
    }

    [Fact]
    public async Task Glio_cancellation_stops_polling_and_still_cleans_up_the_job()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Method == "GET" && request.Path == Job)
            {
                polled.TrySetResult();
                return FixtureHost.Json("""{"status":"processing"}""");
            }
            if (request.Method == "DELETE") deleted.TrySetResult();
            return JobReply(request, "image/png", "/out.png");
        });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations")
        { Content = new StringContent("""{"model":"glio/art","prompt":"sky"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add(Key("glio").Item1, Key("glio").Item2);
        var response = host.Client.SendAsync(request, ct.Token);
        await polled.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var result = await response; });
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(host.Requests, call => call.Method == "GET");
        Assert.Single(host.Requests, call => call.Method == "DELETE");
    }

    [Fact]
    public async Task Missing_credentials_and_unsupported_LiteRouter_edits_do_not_call_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request."));
        using var noKey = await host.PostAsync(Chat, """{"model":"fivedock/vendor/Model","messages":[{"role":"user","content":"hello"}]}""");
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
        using var edit = await host.PostAsync("/v1/images/edits", $$"""{"model":"literouter/art","prompt":"sky","images":[{"image_url":"{{Image}}"}]}""", Key("literouter"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"{id}-fixture");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddFiveDock().AddGlio().AddLiteRouter().AddStreaikReferences(),
            additionalHttpClients: ["fivedock", "glio", "glio-assets", "literouter", "literouter-images"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage TextReply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.glio.io", "/v1/models/") => FixtureHost.Json(GlioModels),
        ("api.literouter.com", "/v1/models") => FixtureHost.Json("""[{"id":"vendor/Model"},{"id":"vendor/art","type":"image"}]"""),
        _ => FixtureHost.Reply(request)
    };

    private static HttpResponseMessage JobReply(FixtureHost.UpstreamRequest request, string mime, string path)
    {
        if (request.Host == "media.glio.test")
        {
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal(path + "?sig=signed-secret", request.Path);
            return Bytes(mime);
        }
        Assert.Equal("api.glio.io", request.Host);
        Assert.Equal("Bearer glio-fixture", request.Headers["Authorization"]);
        return (request.Method, request.Path) switch
        {
            ("POST", Jobs) => FixtureHost.Json("""{"id":"job-1","status":"queued","create_extra":true}"""),
            ("GET", Job) => FixtureHost.Json($$"""
                {"status":"completed","final_result":{"outputs":[{"url":"https://media.glio.test{{path}}?sig=signed-secret"}]},
                 "future":{{Future}},"authorization":"glio-fixture"}
                """),
            ("DELETE", Job) => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException($"Unexpected Glio request: {request.Method} {request.Path}")
        };
    }

    private static HttpResponseMessage Bytes(string mime) => new(HttpStatusCode.OK) { Content = MediaContent(mime) };
    private static ByteArrayContent MediaContent(string mime)
    {
        var content = new ByteArrayContent(Convert.FromBase64String(Base64));
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return content;
    }
}
