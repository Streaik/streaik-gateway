using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class ClodViduVoiceAITests
{
    private const string Chat = "/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string Responses = "/v1/responses";
    private const string Web = "/api/chat";
    private const string ViduApi = "/ent/v2/";
    private const string VoiceApi = "/api/v1/tts/";
    private const string NativeOptions = """{"vendor_option":{"array":[false,0,null,{"new":true}]},"model":"other/model","authorization":"ignored","stream":false}""";
    private static readonly (string, string) ClodKey = ("X-Clod-Key", "clod-fixture");
    private static readonly (string, string) ViduKey = ("X-Vidu-Key", "vidu-fixture");
    private static readonly (string, string) VoiceKey = ("X-VoiceAI-Key", "voice-fixture");

    [Fact]
    public async Task Discovery_uses_authenticated_upstreams_and_lists_typed_models()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host == "newapp.clod.io" ? FixtureHost.Reply(request)
            : FixtureHost.Json("""[{"voice_id":"voice_1","name":"Reader","status":"available"},{"id":"disabled","status":"PENDING"}]"""),
            clodViduVoiceAI: true);
        using var response = await host.GetAsync("/v1/models", ClodKey, ViduKey, VoiceKey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Check("clod/vendor/Model", "language");
        Check("vidu/viduq2", "image");
        Check("vidu/viduq2", "video");
        Check("vidu/audio1.0", "speech");
        Check("voiceai/voiceai-tts-v1-latest", "speech");
        Check("voiceai/voiceai-tts-multilingual-v1-latest/voice_1/nl", "speech");
        Assert.DoesNotContain(models, model => model!["id"]!.GetValue<string>().Contains("disabled", StringComparison.Ordinal));
        Assert.Equal(2, host.Requests.Count);
        var clod = Assert.Single(host.Requests, request => request.Host == "newapp.clod.io");
        Assert.Equal("/v1/models", clod.Path);
        Assert.Equal("Bearer clod-fixture", clod.Headers["Authorization"]);
        var voice = Assert.Single(host.Requests, request => request.Host == "dev.voice.ai");
        Assert.Equal(VoiceApi + "voices", voice.Path);
        Assert.Equal("Bearer voice-fixture", voice.Headers["Authorization"]);

        void Check(string id, string type) => Assert.Contains(models, item => (string?)item!["id"] == id && (string?)item["type"] == type);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Clod_reuses_chat_bridges_and_preserves_scoped_native_options(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(clodViduVoiceAI: true);
        var request = GatewayTests.Request(route, "clod/vendor/Model", stream);
        if (route == Web) request["providerMetadata"] = new JsonObject { ["clod"] = JsonNode.Parse(NativeOptions) };
        else request["clod"] = JsonNode.Parse(NativeOptions);
        using var response = await host.PostAsync(route, request.ToJsonString(), ClodKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Chat) Assert.Contains("\"future_response\":true", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("newapp.clod.io", sent.Host);
        Assert.Equal("Bearer clod-fixture", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["vendor_option"], sent.Body["vendor_option"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["clod"]);
    }

    [Theory]
    [InlineData("/api/images", "viduq2", "")]
    [InlineData("/v1/images/generations", "viduq2", ",\"stream\":true")]
    [InlineData("/v1/images/edits", "viduq1", ",\"images\":[{\"image_url\":\"data:image/png;base64,YWJj\"}]")]
    public async Task Vidu_images_preserve_completed_metadata_and_use_a_credential_free_download(string route, string model, string extra)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            ViduApi + "reference2image" => FixtureHost.Json("""{"task_id":"img_1"}"""),
            ViduApi + "tasks/img_1/creations" => TaskReply("success", "image.webp"),
            "/image.webp" => Media("image/webp"),
            _ => throw new InvalidOperationException(request.Path)
        }, clodViduVoiceAI: true);
        using var response = await host.PostAsync(route, $$"""
            {"model":"vidu/{{model}}","prompt":"a house","providerOptions":{"vidu":{{NativeOptions}}}{{extra}}}
            """, ViduKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("YWJj", wire);
        Assert.Contains("\"providerMetadata\"", wire);
        Assert.Contains("\"upstream_new\":{\"cost\":2}", wire);
        if (extra.Contains("stream", StringComparison.Ordinal)) Assert.Contains("image_generation.completed", wire);
        var sent = host.Requests.First();
        Assert.Equal("api.vidu.com", sent.Host);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal("a house", (string?)sent.Body["prompt"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["vendor_option"], sent.Body["vendor_option"]));
        Assert.Null(sent.Body["stream"]);
        if (model == "viduq1") Assert.Equal("data:image/png;base64,YWJj", (string?)sent.Body["images"]![0]);
        AssertViduAuth(host);
    }

    [Theory]
    [InlineData("text2video", "", 0, 0)]
    [InlineData("img2video", ",\"image\":{\"type\":\"file\",\"mediaType\":\"image/png\",\"data\":\"YWJj\"}", 1, 0)]
    [InlineData("reference2video", ",\"inputReferences\":[{\"type\":\"url\",\"mediaType\":\"image/png\",\"url\":\"https://cdn.example/ref.png\"},{\"type\":\"url\",\"mediaType\":\"video/mp4\",\"url\":\"https://cdn.example/ref.mp4\"}]", 1, 1)]
    [InlineData("start-end2video", ",\"frameImages\":[{\"frameType\":\"last_frame\",\"image\":{\"type\":\"file\",\"mediaType\":\"image/png\",\"data\":\"ZGVm\"}},{\"frameType\":\"first_frame\",\"image\":{\"type\":\"file\",\"mediaType\":\"image/png\",\"data\":\"YWJj\"}}]", 2, 0)]
    public async Task Vidu_video_selects_the_workflow_and_preserves_start_pending_and_completed_metadata(string endpoint, string extra, int images, int videos)
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            ViduApi + "tasks/vid_1/creations" => TaskReply(Interlocked.Increment(ref polls) == 1 ? "processing" : "success", "video.mp4"),
            "/video.mp4" => Media("video/mp4"),
            _ when request.Path == ViduApi + endpoint => FixtureHost.Json("""{"task_id":"vid_1","queue":{"position":1}}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, configure: services => services.AddStreaikReferences(), clodViduVoiceAI: true);
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"vidu/viduq2","prompt":"motion","generateAudio":false,"duration":4,"aspectRatio":"16:9","providerOptions":{"vidu":{{NativeOptions}}}{{extra}}}
            """, ViduKey);
        var operation = JsonNode.Parse(await GatewayTests.Success(start))!;
        Assert.Equal(1, (int?)operation["providerMetadata"]!["vidu"]!["queue"]!["position"]);
        var url = $"/api/videos/{(string?)operation["operation"]}";
        Assert.DoesNotContain("vid_1", url);
        var sent = host.Requests.First();
        Assert.Equal(ViduApi + endpoint, sent.Path);
        Assert.Equal(images, sent.Body!["images"]?.AsArray().Count ?? 0);
        Assert.Equal(videos, sent.Body["videos"]?.AsArray().Count ?? 0);
        if (endpoint == "start-end2video") Assert.EndsWith(",YWJj", (string?)sent.Body["images"]![0]);
        Assert.Equal("viduq2", (string?)sent.Body["model"]);
        Assert.False((bool?)sent.Body["audio"]);
        Assert.Equal(4d, (double?)sent.Body["duration"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["vendor_option"], sent.Body["vendor_option"]));
        using var pending = await host.GetAsync(url, ViduKey);
        Assert.Contains("processing", await GatewayTests.Success(pending));
        using var complete = await host.GetAsync(url, ViduKey);
        var body = JsonNode.Parse(await GatewayTests.Success(complete))!;
        Assert.Equal("completed", (string?)body["status"]);
        Assert.Equal(2, (int?)body["providerMetadata"]!["vidu"]!["upstream_new"]!["cost"]);
        Assert.Equal("YWJj", (string?)body["videos"]![0]!["data"]);
        AssertViduAuth(host);
    }

    [Theory]
    [InlineData("audio1.0", "text2audio")]
    [InlineData("audio-tts", "audio-tts")]
    public async Task Vidu_audio_uses_native_fields_and_reports_the_actual_audio_format(string model, string endpoint)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            ViduApi + "text2audio" => FixtureHost.Json("""{"task_id":"aud_1"}"""),
            ViduApi + "tasks/aud_1/creations" => TaskReply("success", "clip.wav"),
            ViduApi + "audio-tts" => FixtureHost.Json("""{"state":"success","file_url":"https://cdn.example/clip.wav","upstream_new":{"cost":2}}"""),
            "/clip.wav" => Media("audio/wav"),
            _ => throw new InvalidOperationException(request.Path)
        }, clodViduVoiceAI: true);
        using var response = await host.PostAsync("/api/speech", $$"""
            {"model":"vidu/{{model}}","text":"test","voice":"reader","speed":1.25,"outputFormat":"mp3","providerOptions":{"vidu":{{NativeOptions}} } }
            """, ViduKey);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("wav", (string?)body["audio"]!["format"]);
        Assert.Equal("YWJj", (string?)body["audio"]!["base64"]);
        Assert.Equal(2, (int?)body["providerMetadata"]!["vidu"]!["body"]!["upstream_new"]!["cost"]);
        var sent = host.Requests.First();
        Assert.Equal(ViduApi + endpoint, sent.Path);
        Assert.Equal("test", (string?)sent.Body![model == "audio1.0" ? "prompt" : "text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["vendor_option"], sent.Body["vendor_option"]));
        if (model == "audio-tts")
        {
            Assert.Equal("reader", (string?)sent.Body["voice_setting_voice_id"]);
            Assert.Equal(1.25, (double?)sent.Body["voice_setting_speed"]);
        }
        AssertViduAuth(host);
    }

    [Theory]
    [InlineData(Web)]
    [InlineData(Chat)]
    [InlineData(Responses)]
    public async Task Vidu_video_chat_reuses_the_video_bridge_for_dual_modality_model_ids(string route)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            ViduApi + "text2video" => FixtureHost.Json("""{"task_id":"vid_1"}"""),
            ViduApi + "tasks/vid_1/creations" => TaskReply("success", "video.mp4"),
            "/video.mp4" => Media("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        }, configure: services => services.AddStreaikReferences(), clodViduVoiceAI: true);
        var request = GatewayTests.Request(route, "vidu/viduq2", true);
        if (route == Web) request["providerMetadata"] = new JsonObject { ["vidu"] = JsonNode.Parse(NativeOptions) };
        else request["vidu"] = JsonNode.Parse(NativeOptions);
        using var response = await host.PostAsync(route, request.ToJsonString(), ViduKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("YWJj", wire);
        Assert.Contains("upstream_new", wire);
        Assert.NotNull(host.Requests.First().Body!["vendor_option"]);
        AssertViduAuth(host);
    }

    [Theory]
    [InlineData(Web, true)]
    [InlineData(Chat, false)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    public async Task VoiceAI_speech_model_uses_the_existing_audio_chat_adapters(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(_ => Media("audio/mpeg"), clodViduVoiceAI: true);
        var request = GatewayTests.Request(route, "voiceai/voiceai-tts-v1-latest/reader/en", stream);
        if (route == Web) request["providerMetadata"] = new JsonObject { ["voiceai"] = JsonNode.Parse(NativeOptions) };
        else request["voiceai"] = JsonNode.Parse(NativeOptions);
        using var response = await host.PostAsync(route, request.ToJsonString(), VoiceKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("YWJj", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(VoiceApi + "speech", sent.Path);
        Assert.Equal("reader", (string?)sent.Body!["voice_id"]);
        Assert.NotNull(sent.Body["vendor_option"]);
    }

    [Fact]
    public async Task VoiceAI_voice_language_shortcut_and_raw_options_reach_speech_without_rewriting_the_audio_contract()
    {
        await using var host = await FixtureHost.StartAsync(_ =>
        {
            var audio = Media("application/octet-stream");
            audio.Headers.TryAddWithoutValidation("x-request-id", "voice-job");
            audio.Headers.TryAddWithoutValidation("Set-Cookie", "must-not-leak");
            return audio;
        }, clodViduVoiceAI: true);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"voiceai/voiceai-tts-v1-latest/reader/nl","text":"test","voice":"ignored","language":"en","outputFormat":"wave",
              "providerOptions":{"voiceai":{"voice_id":"also-ignored","temperature":0,"top_p":0.8,"custom":{"value":false},"text":"ignored","authorization":"ignored"}}}
            """, VoiceKey);
        var wire = await GatewayTests.Success(response);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal("audio/wav", (string?)result["audio"]!["mediaType"]);
        Assert.Equal("wav", (string?)result["audio"]!["format"]);
        Assert.Contains("voice-job", wire);
        Assert.DoesNotContain("must-not-leak", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(VoiceApi + "speech", sent.Path);
        Assert.Equal("dev.voice.ai", sent.Host);
        Assert.Equal("Bearer voice-fixture", sent.Headers["Authorization"]);
        Assert.Equal("voiceai-tts-v1-latest", (string?)sent.Body!["model"]);
        Assert.Equal("reader", (string?)sent.Body["voice_id"]);
        Assert.Equal("nl", (string?)sent.Body["language"]);
        Assert.Equal("test", (string?)sent.Body["text"]);
        Assert.Equal(0d, (double?)sent.Body["temperature"]);
        Assert.False((bool?)sent.Body["custom"]!["value"]);
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task Vidu_does_not_download_assets_for_failed_tasks_or_fetch_nonpublic_urls()
    {
        var state = "failed";
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            ViduApi + "reference2image" => FixtureHost.Json("""{"task_id":"img_1"}"""),
            ViduApi + "tasks/img_1/creations" => FixtureHost.Json($$"""{"state":"{{state}}","creations":[{"url":"https://127.0.0.1/never.png"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, clodViduVoiceAI: true);
        const string request = """{"model":"vidu/viduq2","prompt":"test"}""";
        using var failed = await host.PostAsync("/api/images", request, ViduKey);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        state = "success";
        using var rejected = await host.PostAsync("/api/images", request, ViduKey);
        Assert.Equal(HttpStatusCode.BadGateway, rejected.StatusCode);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, sent => Assert.Equal("api.vidu.com", sent.Host));
    }

    private static HttpResponseMessage TaskReply(string state, string asset) => FixtureHost.Json($$"""
        {"state":"{{state}}","upstream_new":{"cost":2},"creations":[{"url":"https://cdn.example/{{asset}}"}]}
        """);

    private static HttpResponseMessage Media(string mime)
    {
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("abc"u8.ToArray()) };
        result.Content.Headers.ContentType = new(mime);
        return result;
    }

    private static void AssertViduAuth(FixtureHost host) => Assert.All(host.Requests, request =>
    {
        if (request.Host == "api.vidu.com") Assert.Equal("Token vidu-fixture", request.Headers["Authorization"]);
        else
        {
            Assert.Equal("cdn.example", request.Host);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False(request.Headers.ContainsKey("X-Vidu-Key"));
        }
    });
}
