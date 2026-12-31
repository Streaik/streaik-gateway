using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class EdgeeEagmBytezTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string Images = "/v1/images/generations";
    private const string Inference = "/models/v2/";
    private const string ImageModel = "openai/dall-e-3";
    private const string SpeechModel = "openai/tts-1";
    private const string VideoModel = "wan/v2.6/text-to-video";
    private const string AssetHost = "cdn.example.test";
    private const string Raw = """{"nested":[null,{"number":3}],"flag":true}""";
    private static readonly (string, string) Bytez = Key("bytez");

    [Fact]
    public async Task ModelListingsKeepNestedIdsAndBytezModalitiesWithoutCallingUnconfiguredProviders()
    {
        await using var host = await Start(request =>
        {
            Assert.Contains(request.Host, new[] { "api.edgee.ai", "api.eagmgroup.com" });
            Assert.Equal("/v1/models", request.Path);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""{"data":[{"id":"upstream/Model","owned_by":"upstream","description":"a model","created":1700000000}]}""");
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var configured = await host.GetAsync("/v1/models", Key("edgee"), Key("eagm"), Bytez);
        var models = (await Body(configured))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("upstream", (string?)models["edgee/upstream/Model"]!["owned_by"]);
        Assert.Equal("a model", (string?)models["eagm/upstream/Model"]!["description"]);
        Assert.Equal("image", (string?)models[$"bytez/{ImageModel}"]!["type"]);
        Assert.Equal("speech", (string?)models[$"bytez/{SpeechModel}"]!["type"]);
        Assert.Equal("video", (string?)models[$"bytez/{VideoModel}"]!["type"]);
        Assert.Equal("transcription", (string?)models["bytez/lab/asr"]!["type"]);
        Assert.Equal("music", (string?)models["bytez/lab/music"]!["type"]);
        Assert.Equal("embedding", (string?)models["bytez/lab/vector"]!["type"]);
        Assert.Equal("translate", (string?)models["bytez/lab/nl"]!["tags"]![0]);
        Assert.Equal(2 + Tasks.Count + 1, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task EdgeeKeepsNativeWireProtocolAndUnmappedFields(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var input = GatewayTests.Request(route, "edgee/upstream/Model", stream);
        input["edgee"] = new JsonObject { ["native"] = JsonNode.Parse(Raw), ["model"] = "wrong", ["stream"] = !stream };
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("edgee"), GatewayTests.AnthropicVersion,
            ("anthropic-beta", "fixture-beta"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains(route == Messages && stream ? "\"future_content\":4" : "\"future_response\":true", body);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.edgee.ai", sent.Host);
        Assert.Equal(route, sent.Path);
        Assert.Equal("Bearer fixture-edgee", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("upstream/Model", (string?)sent.Body["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));
        if (route == Messages)
        {
            Assert.Equal(GatewayTests.AnthropicVersion.Item2, sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData("edgee", Vercel, true)]
    [InlineData("eagm", Chat, false)]
    [InlineData("eagm", Responses, false)]
    [InlineData("eagm", Messages, true)]
    [InlineData("eagm", Vercel, true)]
    [InlineData("bytez", Chat, false)]
    [InlineData("bytez", Chat, true)]
    [InlineData("bytez", Responses, false)]
    [InlineData("bytez", Messages, true)]
    [InlineData("bytez", Vercel, true)]
    public async Task CompatibleChatAndBridgesCarryRawOptionsAndResponseMetadata(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Stream ? FixtureHost.Sse($$"""
            {"id":"chat_1","created":1,"model":"upstream/Model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"trace":{{Raw}}}
            """, "[DONE]") : FixtureHost.Json($$"""
            {"id":"chat_1","created":1,"model":"upstream/Model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"trace":{{Raw}}}
            """));
        var input = GatewayTests.Request(route, $"{provider}/upstream/Model", stream);
        var native = new JsonObject { ["native"] = JsonNode.Parse(Raw), ["model"] = "wrong", ["stream"] = !stream };
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = native };
        else input[provider] = native;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains($"\"trace\":{Raw}", body);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(provider switch { "bytez" => "api.bytez.com", "eagm" => "api.eagmgroup.com", _ => "api.edgee.ai" }, sent.Host);
        Assert.Equal(provider == "bytez" ? Inference + "openai" + Chat : Chat, sent.Path);
        Assert.Equal($"{(provider == "bytez" ? "Key" : "Bearer")} fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("upstream/Model", (string?)sent.Body["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));
    }

    [Fact]
    public async Task BytezImagesKeepRawMetadataAndExposeOnlyCompletedFrames()
    {
        await using var host = await Start(request => MediaReply(request, ImageModel, "art.webp", "image/webp"));
        using var image = await host.PostAsync("/api/images", $$"""
            {"model":"bytez/{{ImageModel}}","prompt":"draw","n":2,"seed":9,"size":"512x512","aspectRatio":"1:1",
             "files":[{"type":"file","data":"AQID","mediaType":"image/png"}],
             "providerOptions":{"bytez":{"params":{{Raw}},"text":"wrong","stream":true},"another":{"wrong":true} } }
            """, Bytez);
        var result = await Body(image);
        Assert.Equal("data:image/webp;base64,AQID", (string?)result["images"]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), result["providerMetadata"]!["bytez"]!["trace"]));
        Assert.Equal(new[] { "aspectRatio", "files", "n", "seed", "size" },
            result["warnings"]!.AsArray().Select(w => (string)w!["feature"]!).Order());
        var generation = host.Requests.First();
        Assert.Equal("draw", (string?)generation.Body!["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), generation.Body["params"]));
        Assert.Equal(2, generation.Body.AsObject().Count);

        using var stream = await host.PostAsync(Images, $$"""{"model":"bytez/{{ImageModel}}","prompt":"draw","stream":true}""", Bytez);
        var sse = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", sse);
        Assert.Contains("AQID", sse);
        Assert.Contains($"\"trace\":{Raw}", sse);
        Assert.DoesNotContain("image_generation.partial_image", sse);
    }

    [Fact]
    public async Task BytezSpeechReturnsAudioAndKeepsProviderMetadataOnJsonRoutes()
    {
        await using var host = await Start(request => MediaReply(request, SpeechModel, "voice.ogg", "application/octet-stream"));
        using var speech = await host.PostAsync("/api/speech", $$"""
            {"model":"bytez/{{SpeechModel}}","text":"hello","voice":"unused","outputFormat":"wav",
             "providerOptions":{"bytez":{"params":{{Raw}},"text":"wrong"} } }
            """, Bytez);
        var result = await Body(speech);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("audio/ogg", (string?)result["audio"]!["mediaType"]);
        Assert.Equal("ogg", (string?)result["audio"]!["format"]);
        Assert.Contains(result["warnings"]!.AsArray(), w => (string?)w!["feature"] == "voice");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), result["providerMetadata"]!["bytez"]!["trace"]));
        Assert.Equal("hello", (string?)host.Requests.First().Body!["text"]);
        using var native = await host.PostAsync("/v1/audio/speech", $$"""{"model":"bytez/{{SpeechModel}}","input":"hello"}""", Bytez);
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await native.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task BytezVideoKeepsNativeStartMetadataAndUsesProtectedStatusReferences()
    {
        await using var host = await Start(request => MediaReply(request, VideoModel, "motion.webm", "video/webm"));
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"bytez/{{VideoModel}}","prompt":"move","fps":24,
             "providerOptions":{"bytez":{"params":{{Raw}},"text":"wrong","model":"wrong"} } }
            """, Bytez);
        var initial = await Body(start);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), initial["providerMetadata"]!["bytez"]!["trace"]));
        Assert.Equal("fps", (string?)initial["warnings"]![0]!["feature"]);
        var submitted = Assert.Single(host.Requests);
        Assert.Equal("move", (string?)submitted.Body!["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), submitted.Body["params"]));
        Assert.Equal(2, submitted.Body.AsObject().Count);
        var operation = (string)initial["operation"]!;
        Assert.StartsWith("bytez/", operation);
        Assert.DoesNotContain(AssetHost, operation);

        using var completed = await host.GetAsync("/api/videos/" + operation, Bytez);
        var result = await Body(completed);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal($"bytez/{VideoModel}", (string?)result["response"]!["modelId"]);
        using var broken = await host.GetAsync("/api/videos/bytez/not-an-operation", Bytez);
        Assert.Equal(HttpStatusCode.NotFound, broken.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(ImageModel, "art.png", "image/png", "AQID")]
    [InlineData(VideoModel, "motion.mp4", "video/mp4", "generate_video")]
    public async Task BytezCatalogRoutesMediaModelsOnChatSurfaces(string model, string asset, string mime, string expected)
    {
        await using var host = await Start(request => MediaReply(request, model, asset, mime));
        var video = model == VideoModel;
        var route = video ? Responses : Chat;
        var input = GatewayTests.Request(route, $"bytez/{model}", stream: video);
        using var response = await host.PostAsync(route, input.ToJsonString(), Bytez);
        var body = await GatewayTests.Success(response);
        Assert.Contains(expected, body);
        Assert.Contains($"\"trace\":{Raw}", body);
        Assert.Equal(2, host.Requests.Count(r => !r.Path.StartsWith(Inference + "list/")));
    }

    [Theory]
    [InlineData("https://cdn.example.test/input.wav", "url")]
    [InlineData("data:audio/wav;base64,AQID", "base64")]
    public async Task BytezTranscribesExactlyOneAudioSource(string audio, string field)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"output":"spoken","error":null,"trace":2}"""));
        using var response = await host.PostAsync("/api/transcriptions", $$"""{"model":"bytez/lab/asr","audio":"{{audio}}","mediaType":"audio/wav"}""", Bytez);
        var result = await Body(response);
        Assert.Equal("spoken", (string?)result["text"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["bytez"]!["trace"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Inference + "lab/asr", sent.Path);
        Assert.Equal("fixture-bytez", sent.Headers["Authorization"]);
        Assert.Equal(audio, (string?)sent.Body![field]);
        Assert.Single(sent.Body.AsObject());
    }

    [Fact]
    public async Task BytezChatUsesTranscriptionToolAndNativeTranslationMetadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"output":"spoken","error":null,"trace":2}"""));
        using var transcribed = await host.PostAsync(Vercel, """
            {"model":"bytez/lab/asr","messages":[{"role":"user","id":"file","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Bytez);
        var wire = await GatewayTests.Success(transcribed);
        Assert.Contains("transcribe_audio", wire);
        Assert.Contains("providerExecuted", wire);
        Assert.Contains("spoken", wire);
        using var translated = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "bytez/lab/nl", true).ToJsonString(), Bytez);
        var translation = await GatewayTests.Success(translated);
        Assert.Contains("spoken", translation);
        Assert.Contains("\"trace\":2", translation);
        Assert.DoesNotContain(host.Requests, r => r.Stream);
    }

    [Fact]
    public async Task BytezTextTasksUseNativeOutputsAndIsolatedAssetDelivery()
    {
        await using var host = await Start(r => r.Path == Inference + "lab/nl" ? FixtureHost.Json("""{"error":null,"output":"hallo","trace":5}""")
            : MediaReply(r, "lab/music", "tune.wav", "audio/wav"));
        using var translated = await host.PostAsync(Chat, """{"model":"bytez/lab/nl","messages":[{"role":"user","content":"hello"}]}""", Bytez);
        var result = await Body(translated);
        Assert.Equal("hallo", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal(5, (int?)result["providerMetadata"]!["bytez"]!["trace"]);
        Assert.Equal("hello", (string?)host.Requests.Last().Body!["text"]);
        using var generated = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "bytez/lab/music", true).ToJsonString(), Bytez);
        var wire = await GatewayTests.Success(generated);
        Assert.Contains("audio_generation", wire);
        Assert.Contains("audio/wav", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("providerExecuted", wire);
    }

    [Fact]
    public async Task BytezRejectsUnsupportedEditsAndInvalidInferencePathsBeforeSendingUpstream()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"bytez/{{ImageModel}}","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Bytez);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        using var invalid = await host.PostAsync(Images, """{"model":"bytez/lab/../other","prompt":"draw"}""", Bytez);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("http://cdn.example.test/art.png")]
    [InlineData("https://127.0.0.1/private.png")]
    public async Task BytezDoesNotFetchUntrustedAssetUrls(string url)
    {
        await using var host = await Start(_ => FixtureHost.Json(new JsonObject { ["output"] = url }.ToJsonString()));
        using var response = await host.PostAsync(Images, $$"""{"model":"bytez/{{ImageModel}}","prompt":"draw"}""", Bytez);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("api.bytez.com", Assert.Single(host.Requests).Host);
    }

    private static readonly Dictionary<string, string> Tasks = new()
    {
        ["chat"] = "upstream/Model", ["text-to-image"] = ImageModel, ["text-to-speech"] = SpeechModel,
        ["text-to-video"] = VideoModel, ["text-to-audio"] = "lab/music", ["translation"] = "lab/nl",
        ["automatic-speech-recognition"] = "lab/asr", ["feature-extraction"] = "lab/vector"
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(request =>
        {
            if (!request.Path.StartsWith(Inference + "list/")) return reply(request);
            Assert.Equal("GET", request.Method);
            Assert.Equal("fixture-bytez", request.Headers["Authorization"]);
            if (request.Path == Inference + "list/tasks")
                return FixtureHost.Json(System.Text.Json.JsonSerializer.Serialize(new { output = Tasks.Keys.Append("unsupported") }));
            const string prefix = Inference + "list/models?task=";
            Assert.StartsWith(prefix, request.Path);
            var task = request.Path[prefix.Length..];
            var row = new { task, modelId = Tasks[task] };
            return FixtureHost.Json(System.Text.Json.JsonSerializer.Serialize(new { output = new[] { row, row, new { task, modelId = "../invalid" } } }));
        }, configure: services => services.AddStreaikReferences(), edgeeEagmBytez: true);

    private static HttpResponseMessage MediaReply(FixtureHost.UpstreamRequest request, string model, string asset, string mime)
    {
        if (request.Host == AssetHost)
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal("/" + asset, request.Path);
            Assert.Empty(request.Headers);
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new(mime);
            return new(HttpStatusCode.OK) { Content = content };
        }
        Assert.Equal("api.bytez.com", request.Host);
        Assert.Equal("POST", request.Method);
        Assert.Equal(Inference + model, request.Path);
        Assert.Equal("fixture-bytez", request.Headers["Authorization"]);
        return FixtureHost.Json($$"""{"output":"https://{{AssetHost}}/{{asset}}","error":null,"trace":{{Raw}}}""");
    }

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"fixture-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
