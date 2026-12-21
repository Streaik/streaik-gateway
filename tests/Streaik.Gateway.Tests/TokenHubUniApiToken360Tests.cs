using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class TokenHubUniApiToken360Tests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses";
    private const string CatalogPath = "/api/backend/public/models?size=2000";
    private const string Native = """{"nested":[null,0,false,{"enabled":true}]}""";
    private static readonly (string, string) Hub = ("X-TokenHub-Key", "hub-fixture"), Uni = ("X-UniAPI-Key", "uni-fixture"), Media = ("X-Token360-Key", "360-fixture");

    [Fact]
    public async Task Discovery_keeps_public_catalog_requests_credential_free_and_lists_supported_modalities()
    {
        await using var host = await StartAsync(request => request.Host switch
        {
            "www.tokenhub.link" when request.Path == "/public/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/hub","provider":"publisher","display_name":"Hub Name"}]}"""),
            "www.token360.ai" when request.Path == CatalogPath => FixtureHost.Json("""
                {"data":{"list":[{"name":"vendor/multi","modelType":"CHAT","modelOutputTypes":["text","image"],"contextWindow":"128000"},
                {"name":"audio-understanding","modelType":"SPEECH_TO_TEXT","modelOutputTypes":["text"]},
                {"name":"vector","modelType":"EMBEDDING","modelOutputTypes":["text"]}]}}
                """),
            "api.uniapi.io" when request.Path == "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/uni","owned_by":"universe"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream request: {request.Host}{request.Path}")
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(unconfigured))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Hub, Uni, Media);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Equal("Hub Name", (string?)models.Single(row => (string?)row!["id"] == "tokenhub/vendor/hub")!["name"]);
        Assert.Equal("universe", (string?)models.Single(row => (string?)row!["id"] == "uniapi/vendor/uni")!["owned_by"]);
        Assert.Equal(new[] { "image", "language" }, models.Where(row => (string?)row!["id"] == "token360/vendor/multi")
            .Select(row => (string?)row!["type"]).Order().ToArray());
        Assert.Equal("transcription", (string?)models.Single(row => (string?)row!["id"] == "token360/audio-understanding")!["type"]);
        Assert.DoesNotContain(models, row => (string?)row!["id"] == "token360/vector");
        Assert.All(host.Requests.Where(request => request.Host.StartsWith("www.", StringComparison.Ordinal)), request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal("Bearer uni-fixture", host.Requests.Single(request => request.Host == "api.uniapi.io").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("tokenhub", Chat, Chat)]
    [InlineData("tokenhub", Messages, Chat)]
    [InlineData("tokenhub", Responses, Chat)]
    [InlineData("uniapi", Chat, Chat)]
    [InlineData("uniapi", Messages, Chat)]
    [InlineData("uniapi", Responses, Responses)]
    [InlineData("token360", Chat, Chat)]
    [InlineData("token360", Messages, Messages)]
    [InlineData("token360", Responses, Responses)]
    public async Task Text_protocols_use_native_endpoints_or_existing_bridges_and_keep_extensions(string provider, string route, string upstream)
    {
        var (key, upstreamHost) = Provider(provider);
        await using var host = await StartAsync(request => request.Path == CatalogPath ? FixtureHost.Json("[]") : FixtureHost.Reply(request));
        foreach (var stream in new[] { false, true })
        {
            var input = JsonNode.Parse(route == Responses ? """{"input":"request"}"""
                : """{"messages":[{"role":"user","content":"request"}]}""")!.AsObject();
            if (route == Messages) input["max_tokens"] = 20;
            input["model"] = provider + "/vendor/text";
            input["stream"] = stream;
            input[provider] = JsonNode.Parse($$"""{"vendor_extension":{{Native}},"model":"replacement","stream":false,"authorization":"replacement"}""");
            using var result = await host.PostAsync(route, input.ToJsonString(), key, ("anthropic-version", "2023-06-01"));
            var wire = await GatewayTests.Success(result);
            Assert.Contains("hello", wire);
            Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);
            var request = host.Requests.Last();
            Assert.Equal(upstreamHost, request.Host);
            Assert.Equal(upstream, request.Path);
            Assert.Equal(stream, request.Stream);
            Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
            Assert.Equal("vendor/text", (string?)request.Body!["model"]);
            Assert.Equal(Native, request.Body["vendor_extension"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            if (upstream == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
        }
    }

    [Theory]
    [InlineData("tokenhub")]
    [InlineData("uniapi")]
    [InlineData("token360")]
    public async Task Vercel_chat_transfers_scoped_options_and_retains_native_metadata(string provider)
    {
        var (key, upstreamHost) = Provider(provider);
        await using var host = await StartAsync(request => request.Path == CatalogPath ? FixtureHost.Json("[]") : FixtureHost.Reply(request));
        using var result = await host.PostAsync("/api/chat", $$"""
            {"model":"{{provider}}/vendor/text","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"request"}]}],
             "providerMetadata":{"{{provider}}":{"vendor_extension":{{Native}} } } }
            """, key);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        Assert.Equal(Native, host.Requests.Single(request => request.Host == upstreamHost).Body!["vendor_extension"]!.ToJsonString());
    }

    [Fact]
    public async Task Image_url_is_inlined_without_credentials_and_edit_stream_keeps_native_fields()
    {
        await using var host = await StartAsync(request => (request.Host, request.Path) switch
        {
            ("assets.example.com", "/image.png?signature=hidden") => Binary("image/png"),
            ("api.token360.ai", "/v1/images/generations") when request.Stream => FixtureHost.Sse(
                $$"""{"type":"image_generation.partial_image","b64_json":"AQID","partial_image_index":0,"diagnostics":{{Native}}}""",
                """{"type":"image_generation.completed","b64_json":"BAUG"}""", "[DONE]"),
            ("api.token360.ai", "/v1/images/generations") => FixtureHost.Json($$"""
                {"created":1,"data":[{"url":"https://assets.example.com/image.png?signature=hidden","vendor_data":{{Native}}}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var gen = await host.PostAsync("/v1/images/generations", """{"model":"token360/img","prompt":"draw"}""", Media);
        var body = await Body(gen);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.Equal(Native, body["providerMetadata"]!["token360"]!["data"]![0]!["vendor_data"]!.ToJsonString());
        Assert.DoesNotContain("signature", body.ToJsonString());
        Assert.False(host.Requests.Single(request => request.Host == "assets.example.com").Headers.ContainsKey("Authorization"));
        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"token360/img","prompt":"edit","images":[{"image_url":"https://inputs.example.com/input.png"}],
             "mask":{"image_url":"https://inputs.example.com/mask.png"},"stream":true,"partial_images":1,
             "token360":{"extra":{{Native}},"mask":"ignored","images":["ignored"]} }
            """, Media);
        var events = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.partial_image", events);
        Assert.Contains("image_edit.completed", events);
        Assert.Contains(Native, events);
        var upstream = host.Requests.Last().Body!;
        Assert.Equal("https://inputs.example.com/input.png", (string?)upstream["images"]![0]);
        Assert.Equal("https://inputs.example.com/mask.png", (string?)upstream["mask"]);
        Assert.Equal(Native, upstream["extra"]!.ToJsonString());
    }

    [Fact]
    public async Task Speech_and_transcription_preserve_batch_metadata_and_support_existing_stream_framing()
    {
        await using var host = await StartAsync(request => request.Path switch
        {
            "/v1/audio/speech" => FixtureHost.Json($$"""{"audio":"https://assets.example.com/clip.wav?signature=hidden","format":"wav","diagnostics":{{Native}}}"""),
            "/clip.wav?signature=hidden" => Binary("audio/wav"),
            "/v1/audio/transcriptions" => FixtureHost.Json($$"""
                {"text":"heard","language":"en","duration":1.2,"segments":[{"text":"heard","start":0,"end":1.2}],"diagnostics":{{Native}}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"token360/voice","text":"speak","outputFormat":"wav","language":"en","providerOptions":{"token360":{"voice_id":"one"}}}
            """, Media);
        Assert.Contains(Native, (await Body(speech))["providerMetadata"]!["token360"]!.ToJsonString());
        var synthesis = host.Requests.First();
        Assert.Equal("en", (string?)synthesis.Body!["language_type"]);
        Assert.Equal("wav", (string?)synthesis.Body["audio_format"]);
        Assert.Equal("one", (string?)synthesis.Body["voice_id"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
        using var sse = await host.PostAsync("/v1/audio/speech", """{"model":"token360/voice","input":"speak","stream_format":"sse"}""", Media);
        var spoken = await GatewayTests.Success(sse);
        Assert.Contains("AQID", spoken);
        Assert.Contains("diagnostics", spoken);
        Assert.DoesNotContain("signature", spoken);

        using var transcript = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"token360/asr","providerOptions":{"token360":{"file_url":"https://inputs.example.com/audio.wav","vendor":{{Native}} } } }
            """, Media);
        var result = await Body(transcript);
        Assert.Equal("heard", (string?)result["text"]);
        Assert.Equal(Native, result["providerMetadata"]!["token360"]!["diagnostics"]!.ToJsonString());
        Assert.Contains("file_url", host.Requests.Last().RawBody);
        Assert.DoesNotContain("filename", host.Requests.Last().RawBody);
        using var multipart = new MultipartFormDataContent { { new StringContent("token360/asr"), "model" }, { new StringContent("true"), "stream" } };
        using var input = new ByteArrayContent([1, 2, 3]);
        input.Headers.ContentType = new("audio/wav");
        multipart.Add(input, "file", "clip.wav");
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", multipart, Media);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(streamed));
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody);
        Assert.Contains("filename=clip.wav", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData("IMAGE_GENERATION", "/v1/images/generations", """{"type":"text","text":"draw"}""")]
    [InlineData("TEXT_TO_SPEECH", "/v1/audio/speech", """{"type":"text","text":"say it"}""")]
    [InlineData("SPEECH_TO_TEXT", "/v1/audio/transcriptions", """{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}""")]
    public async Task Vercel_chat_uses_catalog_modality_for_media_without_slug_heuristics(string type, string endpoint, string part)
    {
        await using var host = await StartAsync(request => request.Path switch
        {
            CatalogPath => FixtureHost.Json($$"""[{"name":"vendor/opaque","modelType":"{{type}}"}]"""),
            "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
            "/v1/audio/speech" => FixtureHost.Json("""{"audio":"AQID","format":"wav"}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"heard"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"token360/vendor/opaque","messages":[{"id":"u","role":"user","parts":[{{part}}]}]}
            """, Media);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(type == "SPEECH_TO_TEXT" ? "heard" : "AQID", wire);
        Assert.Equal(endpoint, host.Requests.Single(request => request.Host == "api.token360.ai").Path);
    }

    [Fact]
    public async Task Video_polling_is_stateless_retryable_and_never_deletes_the_asset()
    {
        var poll = 0;
        await using var host = await StartAsync(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/videos") => FixtureHost.Json($$"""{"id":"vid-1","status":"queued","diagnostics":{{Native}}}"""),
            ("GET", "/v1/videos/vid-1") when Interlocked.Increment(ref poll) == 1 => FixtureHost.Json("""{"id":"vid-1","status":"running"}"""),
            ("GET", "/v1/videos/vid-1") => FixtureHost.Json($$"""{"id":"vid-1","status":"completed","diagnostics":{{Native}}}"""),
            ("GET", "/v1/videos/vid-1/content?format=binary") => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Method + " " + request.Path)
        });
        using var submitted = await host.PostAsync("/api/videos", $$"""
            {"model":"token360/vendor/video","prompt":"move","n":2,"image":{"type":"url","url":"https://inputs.example.com/start.png"},
             "providerOptions":{"token360":{"model":"ignored","diagnostics":{{Native}} } } }
            """, Media);
        var start = await Body(submitted);
        Assert.Equal(Native, start["providerMetadata"]!["token360"]!["diagnostics"]!.ToJsonString());
        var request = host.Requests.First().Body!;
        Assert.Equal("vendor/video", (string?)request["model"]);
        Assert.Equal(2, (int?)request["sample_count"]);
        Assert.Equal("https://inputs.example.com/start.png", (string?)request["frame_images"]![0]!["image_url"]!["url"]);
        var path = "/api/videos/" + (string?)start["operation"];
        using var pending = await host.GetAsync(path, Media);
        Assert.Equal("running", (string?)(await Body(pending))["providerMetadata"]!["token360"]!["status"]);
        for (var i = 0; i < 2; i++)
        {
            using var status = await host.GetAsync(path, Media);
            var done = await Body(status);
            Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
            Assert.Equal(Native, done["providerMetadata"]!["token360"]!["diagnostics"]!.ToJsonString());
        }
        using var invalid = await host.GetAsync("/api/videos/token360/not-an-operation", Media);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(2, host.Requests.Count(request => request.Path.EndsWith("/content?format=binary", StringComparison.Ordinal)));
        Assert.DoesNotContain(host.Requests, request => request.Method == "DELETE");
    }

    private static Task<FixtureHost> StartAsync(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddTokenHub().AddUniAPI().AddToken360(),
            additionalHttpClients: ["tokenhub", "tokenhub-catalog", "uniapi", "token360", "token360-catalog", "token360-assets"]);

    private static ((string, string), string) Provider(string provider) => provider switch
    {
        "tokenhub" => (Hub, "tokenhub.link"), "uniapi" => (Uni, "api.uniapi.io"), _ => (Media, "api.token360.ai")
    };

    private static HttpResponseMessage Binary(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
