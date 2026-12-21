using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.InferenceClub;
using Streaik.Providers.LightOn;
using Streaik.Providers.LovelyRouter;

namespace Streaik.Gateway.Tests;

public sealed class LovelyRouterLightOnInferenceClubTests
{
    private const string Lovely = "lovelyrouter", Light = "lighton", Club = "inferenceclub";
    private const string LovelyHost = "lovelyrouter.com", LightHost = "api.lighton.ai", ClubHost = "api.inference.club", Assets = "club-assets.example.test";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Images = "/v1/images/generations", Edits = "/v1/images/edits", Transcription = "/v1/audio/transcriptions";
    private const string Raw = "{\"nested\":[false,null,12345678901234567890.12345]}";
    private const string ClubCatalog = """
        {"data":[{"id":"vendor/Text","service_type":"llm"},{"id":"paint","service_type":"image"},
        {"id":"say","service_type":"tts"},{"id":"clone","service_type":"tts","supported_features":["voice-cloning"]},
        {"id":"song","service_type":"music"},{"id":"hear","service_type":"stt"},{"id":"movie","service_type":"video"},
        {"id":"unsupported","service_type":"unknown"},{"id":"retired","service_type":"llm","active":false}]}
        """;
    private const string LightCatalog = """
        [{"technical_name":"Vision/One","name":"Vision 1","model_type":"Vision Language Model","enabled":true},
        {"technical_name":"embed","name":"Embed","model_type":"Embedding Model","enabled":true},
        {"technical_name":"off","name":"Off","model_type":"Large Language Model","enabled":false}]
        """;

    [Fact]
    public async Task Discovery_uses_native_types_pricing_and_authentication()
    {
        await using var host = await Start(request => request.Host switch
        {
            LovelyHost when request.Path == "/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"gpt-router","display_name":"GPT Router","context_length":32000,"pricing":{"input":1,"output":2,"cache_read":0.25}}]}
                """),
            LightHost when request.Path == "/api/v3/instance/models" => FixtureHost.Json(LightCatalog),
            ClubHost when request.Path == "/v1/models" => FixtureHost.Json(ClubCatalog),
            _ => Unexpected(request)
        }, allowPublicCatalog: true);
        using var anonymous = await host.GetAsync("/v1/models");
        var catalog = await Body(anonymous);
        var model = Assert.Single(catalog["data"]!.AsArray());
        Assert.Equal("lovelyrouter/gpt-router", (string?)model!["id"]);
        Assert.Equal(32000, (int?)model["context_window"]);
        Assert.Equal(.000001m, (decimal?)model["pricing"]!["input"]);
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests).Headers.Keys);

        using var keyed = await host.GetAsync("/v1/models", Key(Light), Key(Club));
        var models = (await Body(keyed))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!, row => (string?)row!["type"]);
        foreach (var (id, type) in new[] { ("lighton/Vision/One", "language"), ("lighton/embed", "embedding"), ("inferenceclub/paint", "image"),
            ("inferenceclub/say", "speech"), ("inferenceclub/song", "speech"), ("inferenceclub/hear", "transcription"), ("inferenceclub/movie", "video") })
            Assert.Equal(type, models[id]);
        Assert.DoesNotContain("lighton/off", models.Keys);
        Assert.DoesNotContain("inferenceclub/retired", models.Keys);
        AssertAuth(Assert.Single(host.Requests, request => request.Host == LightHost), Light);
        AssertAuth(Assert.Single(host.Requests, request => request.Host == ClubHost), Club);
    }

    [Theory]
    [InlineData(Lovely, "claude-router", Messages, Messages, true)]
    [InlineData(Lovely, "claude-router", Messages, Messages, false)]
    [InlineData(Lovely, "gpt-router", Responses, Responses, false)]
    [InlineData(Lovely, "gpt-router", Responses, Responses, true)]
    [InlineData(Lovely, "gpt-router", Messages, Chat, false)]
    [InlineData(Lovely, "claude-router", Responses, Chat, true)]
    [InlineData(Lovely, "gpt-router", Vercel, Chat, true)]
    [InlineData(Light, "Vision/One", Chat, "/api/v3/chat/completions", false)]
    [InlineData(Light, "Vision/One", Messages, "/api/v3/chat/completions", true)]
    [InlineData(Light, "Vision/One", Vercel, "/api/v3/chat/completions", true)]
    [InlineData(Club, "vendor/Text", Chat, Chat, false)]
    [InlineData(Club, "vendor/Text", Responses, Chat, true)]
    [InlineData(Club, "vendor/Text", Messages, Chat, false)]
    [InlineData(Club, "vendor/Text", Vercel, Chat, true)]
    public async Task Text_protocols_preserve_extension_data_on_native_and_bridged_routes(string provider, string model, string route, string upstream, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/models"
            ? FixtureHost.Json(request.Host == ClubHost ? ClubCatalog : "{\"data\":[]}")
            : request.Path == upstream ? FixtureHost.Reply(request with { Path = upstream == "/api/v3/chat/completions" ? Chat : upstream }) : Unexpected(request));
        var body = GatewayTests.Request(route, $"{provider}/{model}", stream);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse($$$$"""
            {"{{{{provider}}}}":{"native_config":{{{{Raw}}}},"model":"forged","authorization":"forged"},"other":{"ignored":true}}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(upstream == Messages && stream ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(provider switch { Lovely => LovelyHost, Light => LightHost, _ => ClubHost }, sent.Host);
        AssertAuth(sent, provider);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(Raw, sent.Body["native_config"]!.ToJsonString());
        Assert.DoesNotContain("forged", sent.RawBody);
        Assert.DoesNotContain("ignored", sent.RawBody);
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (upstream == Responses) Assert.False((bool?)sent.Body["store"]);
        if (provider == Club && stream) Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
    }

    [Theory]
    [InlineData("/v1/embeddings")]
    [InlineData("/api/embeddings")]
    public async Task LightOn_embeddings_forward_native_options_and_keep_safe_response_metadata(string route)
    {
        await using var host = await Start(request => request.Path == "/api/v3/embeddings"
            ? FixtureHost.Json($$"""{"object":"list","data":[{"index":0,"object":"embedding","embedding":[0.25,0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"native_result":{{Raw}}}""") : Unexpected(request));
        var source = route.StartsWith("/api/", StringComparison.Ordinal) ? "\"values\":[\"hello\"]" : "\"input\":[\"hello\"]";
        using var response = await host.PostAsync(route, $$$$"""{"model":"lighton/embed",{{{{source}}}},"providerOptions":{"lighton":{"native_config":{{{{Raw}}}}}}}""", Key(Light));
        var result = await GatewayTests.Success(response);
        Assert.Contains("0.25", result);
        if (route == "/api/embeddings") Assert.Contains("native_result", result);
        else Assert.Equal("lighton/embed", (string?)JsonNode.Parse(result)!["model"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("embed", (string?)sent.Body!["model"]);
        Assert.Equal(Raw, sent.Body["native_config"]!.ToJsonString());
        AssertAuth(sent, Light);
    }

    [Fact]
    public async Task InferenceClub_images_poll_and_inline_batches_and_stream_multipart_edits_with_mask()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (ClubHost, "/v1/models") => FixtureHost.Json(ClubCatalog),
            (ClubHost, Images) => FixtureHost.Json("""{"object":"inference.job","status":"QUEUED","id":42}"""),
            (ClubHost, "/v1/jobs/42") => FixtureHost.Json($$"""
                {"id":42,"status":"PROCESSED","media":[{"url":"https://{{Assets}}/draw.png?sig=private","native":{{Raw}}},{"b64_json":"BAUG"}],"api_key":"inferenceclub-key"}
                """),
            (ClubHost, Edits) => FixtureHost.Json("""{"data":[{"b64_json":"AQID"},{"b64_json":"BAUG"}]}"""),
            (Assets, "/draw.png?sig=private") => Binary("image/png"),
            _ => Unexpected(request)
        });
        using var batch = await host.PostAsync(Images, $$$$"""
            {"model":"inferenceclub/paint","prompt":"draw","n":2,"providerOptions":{"inferenceclub":{"native_config":{{{{Raw}}}}}}}
            """, Key(Club));
        var result = await Body(batch);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("BAUG", (string?)result["data"]![1]!["b64_json"]);
        Assert.Equal(Raw, result["providerMetadata"]![Club]!["media"]![0]!["native"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        Assert.DoesNotContain("inferenceclub-key", result.ToJsonString());
        Assert.Equal(Raw, Assert.Single(host.Requests, request => request.Path == Images).Body!["native_config"]!.ToJsonString());
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests, request => request.Host == Assets).Headers.Keys);
        using var chat = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "inferenceclub/paint", true).ToJsonString(), Key(Club));
        Assert.Contains("data:image/png;base64,AQID", await GatewayTests.Success(chat));

        using var form = new MultipartFormDataContent { { new StringContent("inferenceclub/paint"), "model" }, { new StringContent("edit"), "prompt" },
            { new StringContent("true"), "stream" }, { new StringContent($$"""{"native_config":{{Raw}}}"""), Club } };
        form.Add(BinaryContent("image/png"), "image[]", "one.png");
        form.Add(BinaryContent("image/png"), "image[]", "two.png");
        form.Add(BinaryContent("image/png"), "mask", "mask.png");
        using var edit = await host.PostFormAsync(Edits, form, Key(Club));
        var events = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", events);
        Assert.Contains("AQID", events);
        Assert.Contains("BAUG", events);
        var native = Assert.Single(host.Requests, request => request.Path == Edits);
        Assert.Contains("one.png", native.RawBody);
        Assert.Contains("two.png", native.RawBody);
        Assert.Contains("mask.png", native.RawBody);
        Assert.Contains(Raw, native.RawBody);
    }

    [Theory]
    [InlineData("say", "/v1/audio/speech", "input")]
    [InlineData("clone", "/v1/voice/generations", "input")]
    [InlineData("song", "/v1/music/generations", "prompt")]
    public async Task InferenceClub_audio_selects_the_native_route_and_returns_binary_or_job_audio(string model, string path, string textField)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(ClubCatalog),
            "/api/inference/assets/sound.wav?key=private" => Binary("audio/wav"),
            "/v1/jobs/audio-1" => FixtureHost.Json($$"""{"id":"audio-1","status":"PROCESSED","media":[{"kind":"audio","url":"https://{{ClubHost}}/api/inference/assets/sound.wav?key=private"}],"native_result":{{Raw}}}"""),
            _ when request.Path == path && model == "say" => Binary("audio/wav"),
            _ when request.Path == path => FixtureHost.Json("""{"id":"audio-1","object":"inference.job","status":"QUEUED"}"""),
            _ => Unexpected(request)
        });
        using var audio = await host.PostAsync("/api/speech", $$$$"""
            {"model":"inferenceclub/{{{{model}}}}","text":"hello","outputFormat":"wav","language":"en","providerOptions":{"inferenceclub":{"native_config":{{{{Raw}}}}}}}
            """, Key(Club));
        var result = await Body(audio);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(path, sent.Path);
        Assert.Equal("hello", (string?)sent.Body![textField]);
        Assert.Equal("en", (string?)sent.Body["language"]);
        Assert.Equal("wav", (string?)sent.Body[model == "song" ? "audio_format" : "response_format"]);
        Assert.Equal(Raw, sent.Body["native_config"]!.ToJsonString());
        if (model != "say")
        {
            Assert.Equal(Raw, result["providerMetadata"]![Club]!["native_result"]!.ToJsonString());
            Assert.DoesNotContain("key=private", result.ToJsonString());
            AssertAuth(Assert.Single(host.Requests, request => request.Path.StartsWith("/api/inference/assets/", StringComparison.Ordinal)), Club);
        }
        else
        {
            using var stream = await host.PostAsync("/v1/audio/speech", """{"model":"inferenceclub/say","input":"hello","stream_format":"sse"}""", Key(Club));
            Assert.Contains("speech.audio.done", await GatewayTests.Success(stream));
        }
    }

    [Fact]
    public async Task InferenceClub_transcription_preserves_verbose_JSON_and_rejects_streaming()
    {
        await using var host = await Start(request => request.Path == Transcription
            ? FixtureHost.Json($$"""{"text":"hello","language":"en","duration":1.5,"segments":[{"text":"hello","start":0,"end":1.5}],"native_result":{{Raw}}}""") : Unexpected(request));
        using var form = TranscriptForm(false);
        using var openAI = await host.PostFormAsync(Transcription, form, Key(Club));
        Assert.Equal(Raw, (await Body(openAI))["native_result"]!.ToJsonString());
        var upload = Assert.Single(host.Requests);
        Assert.Contains("verbose_json", upload.RawBody);
        Assert.Contains("timestamp_granularities[]", upload.RawBody);
        Assert.Contains(Raw, upload.RawBody);

        using var request = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"inferenceclub/hear","audio":"AQID","mediaType":"audio/wav","providerOptions":{"inferenceclub":{"native_config":{{{{Raw}}}}}}}
            """, Key(Club));
        var sdk = await Body(request);
        Assert.Equal("hello", (string?)sdk["segments"]![0]!["text"]);
        Assert.Equal(Raw, sdk["providerMetadata"]![Club]!["native_result"]!.ToJsonString());

        using var stream = TranscriptForm(true);
        using var rejected = await host.PostFormAsync(Transcription, stream, Key(Club));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task InferenceClub_video_polls_statelessly_and_handles_terminal_outcomes()
    {
        string operation;
        await using (var first = await Start(request => request.Path == "/v1/videos/generations"
            ? FixtureHost.Json("""{"id":"video-1","object":"inference.job","status":"QUEUED"}""") : Unexpected(request)))
        {
            using var response = await first.PostAsync("/api/videos", $$$$"""
                {"model":"inferenceclub/movie","prompt":"draw","resolution":"640x480","frameImages":[{"frameType":"first_frame","image":{"type":"file","data":"AQID","mediaType":"image/png"}}],
                "providerOptions":{"inferenceclub":{"native_config":{{{{Raw}}}}}}}
                """, Key(Club));
            operation = $"/api/videos/{(string?)(await Body(response))["operation"]}";
            var sent = Assert.Single(first.Requests).Body!;
            Assert.Equal("data:image/png;base64,AQID", (string?)sent["image"]);
            Assert.Equal(640, (int?)sent["width"]);
            Assert.Equal(480, (int?)sent["height"]);
            Assert.True((bool?)sent["async"]);
            Assert.Equal(Raw, sent["native_config"]!.ToJsonString());
        }
        var polls = 0;
        await using var second = await Start(request => (request.Host, request.Path) switch
        {
            (ClubHost, "/v1/jobs/video-1") => Interlocked.Increment(ref polls) switch
            {
                1 => FixtureHost.Json("""{"id":"video-1","status":"PROCESSING"}"""),
                2 => FixtureHost.Json($$"""{"id":"video-1","status":"PROCESSED","media":[{"kind":"video","url":"https://{{Assets}}/movie.mp4?sig=private"}],"native_result":{{Raw}}}"""),
                _ => FixtureHost.Json("""{"id":"video-1","status":"FAILED","error":"The job failed."}""")
            },
            (Assets, "/movie.mp4?sig=private") => Binary("video/mp4"),
            _ => Unexpected(request)
        });
        using var pending = await second.GetAsync(operation, Key(Club));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await second.GetAsync(operation, Key(Club));
        var video = await Body(completed);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.Equal(Raw, video["providerMetadata"]![Club]!["native_result"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", video.ToJsonString());
        Assert.DoesNotContain("Authorization", Assert.Single(second.Requests, request => request.Host == Assets).Headers.Keys);
        using var failed = await second.GetAsync(operation, Key(Club));
        Assert.Equal("The job failed.", (string?)(await Body(failed))["error"]);
    }

    private static MultipartFormDataContent TranscriptForm(bool stream)
    {
        var form = new MultipartFormDataContent { { new StringContent("inferenceclub/hear"), "model" },
            { new StringContent("verbose_json"), "response_format" }, { new StringContent(stream ? "true" : "false"), "stream" },
            { new StringContent("segment"), "timestamp_granularities[]" }, { new StringContent($$"""{"native_config":{{Raw}}}"""), Club } };
        form.Add(BinaryContent("audio/wav"), "file", "audio.wav");
        return form;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, bool allowPublicCatalog = false)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddLovelyRouter().AddLightOn().AddInferenceClub(),
            additionalHttpClients: [Lovely, Light, Club, "inferenceclub-assets"], configureHost: builder =>
                builder.Configuration["Providers:lovelyrouter:AllowKeylessModelListing"] = allowPublicCatalog ? "true" : "false");

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"{provider}-key");
    private static void AssertAuth(FixtureHost.UpstreamRequest request, string provider) => Assert.Equal($"Bearer {provider}-key", request.Headers["Authorization"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static ByteArrayContent BinaryContent(string type) => new([1, 2, 3]) { Headers = { ContentType = new(type) } };
    private static HttpResponseMessage Binary(string type) => new(HttpStatusCode.OK) { Content = BinaryContent(type) };
    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest request) => throw new InvalidOperationException($"Unexpected upstream: {request.Method} {request.Host}{request.Path}");
}
