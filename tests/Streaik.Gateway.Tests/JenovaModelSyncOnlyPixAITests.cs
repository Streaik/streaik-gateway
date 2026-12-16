using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Jenova;
using Streaik.Providers.ModelSync;
using Streaik.Providers.OnlyPixAI;

namespace Streaik.Gateway.Tests;

public sealed class JenovaModelSyncOnlyPixAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Jenova = "api.jenova.ai", ModelSync = "api.modelsync.ai", OnlyPix = "api.onlypixai.com", Assets = "assets.example.com";
    private const string Native = """{"future":[null,false,{"precision":12345678901234567890.12345}]}""";

    [Fact]
    public async Task Discovery_uses_the_native_catalogs_and_does_not_send_a_key_to_ModelSyncs_public_endpoint()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Jenova, "/v1/agents") => Auth(request, "jenova", """{"agents":[{"agent":"helper","display_name":"Helper"}]}"""),
            (Jenova, "/v1/models") => Auth(request, "jenova", """{"models":[{"id":"thinker","thinking_variant":"high"}]}"""),
            (ModelSync, "/v1/models") when !request.Headers.ContainsKey("Authorization") => FixtureHost.Json("""{"models":[{"id":"vendor/Text","name":"ModelSync Text"}]}"""),
            (OnlyPix, "/v1/models") => Auth(request, "onlypixai", """{"data":[{"id":"audio/minimax-speech"},{"id":"audio/minimax-voice-cloning"},{"id":"image/draw"},{"id":"video/movie"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Host}{request.Path}")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("jenova"), Key("modelsync"), Key("onlypixai"));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("Helper", (string?)models["jenova/agent/helper"]!["name"]);
        Assert.Contains("high", (string?)models["jenova/model/thinker"]!["description"]);
        Assert.Equal("ModelSync Text", (string?)models["modelsync/vendor/Text"]!["name"]);
        Assert.Equal("speech", (string?)models["onlypixai/audio/minimax-speech"]!["type"]);
        Assert.Equal("image", (string?)models["onlypixai/image/draw"]!["type"]);
        Assert.Equal("video", (string?)models["onlypixai/video/movie"]!["type"]);
        Assert.DoesNotContain("onlypixai/audio/minimax-voice-cloning", models.Keys);
        Assert.Equal(4, host.Requests.Count);
    }

    [Theory]
    [InlineData("modelsync", Chat, false, Chat)]
    [InlineData("modelsync", Chat, true, Chat)]
    [InlineData("modelsync", Responses, false, Chat)]
    [InlineData("modelsync", Messages, true, Chat)]
    [InlineData("modelsync", Vercel, true, Chat)]
    [InlineData("onlypixai", Chat, true, Chat)]
    [InlineData("onlypixai", Messages, false, "/anthropic/v1/messages")]
    [InlineData("onlypixai", Messages, true, "/anthropic/v1/messages")]
    [InlineData("onlypixai", Responses, false, Responses)]
    [InlineData("onlypixai", Responses, true, Responses)]
    [InlineData("onlypixai", Vercel, true, Chat)]
    public async Task Text_routes_keep_native_extensions_and_protect_routing_controls(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(provider == "modelsync" ? ModelSync : OnlyPix, request.Host);
            Assert.Equal(upstream, request.Path);
            CheckAuth(request, provider);
            Assert.Equal("vendor/Text", (string?)request.Body!["model"]);
            Assert.Equal(stream, request.Stream);
            Assert.Equal(Native, request.Body["opaque"]!.ToJsonString());
            Assert.Null(request.Body[provider]);
            Assert.Null(request.Body["authorization"]);
            if (upstream == "/anthropic/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request with { Path = upstream == "/anthropic/v1/messages" ? Messages : upstream });
        });
        var body = Turn(route, provider + "/vendor/Text", stream);
        var options = JsonNode.Parse("""{"model":"forged","stream":false,"authorization":"forged","opaque":NATIVE}""".Replace("NATIVE", Native))!;
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        if (upstream == Chat || upstream == Responses && stream) Assert.Contains("future_response", output);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Vercel, true)]
    public async Task Jenova_continues_a_session_with_raw_options_and_returns_native_run_metadata(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal((Jenova, "/v1/sessions/session-1/messages"), (request.Host, request.Path));
            CheckAuth(request, "jenova");
            Assert.Equal(Native, request.Body!["opaque"]!.ToJsonString());
            Assert.Equal("greet", (string?)request.Body["content"]);
            Assert.Equal(stream, request.Stream);
            Assert.Null(request.Body["agent"]);
            Assert.Null(request.Body["session_id"]);
            Assert.Null(request.Body["raw"]);
            Assert.Equal("once", request.Headers["Idempotency-Key"]);
            return stream ? NamedSse(
                ("stream_thinking", """{"content":"a thought","run_id":"run-1"}"""),
                ("stream_delta", """{"chunk_content":"hello Jenova"}"""),
                ("warning", """{"native_warning":[null,42]}"""),
                ("stream_ended", """{"success":true,"diagnostic":{"nested":[false,null]}}"""))
                : FixtureHost.Json("""{"content":"hello Jenova","run_id":"run-1","diagnostic":{"nested":[false,null]},"api_key":"jenova-fixture"}""");
        });
        var body = Turn(route, "jenova/agent/helper", stream);
        var options = new JsonObject { ["session_id"] = "session-1", ["opaque"] = JsonNode.Parse(Native), ["raw"] = JsonNode.Parse("{}") };
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["jenova"] = options };
        else
        {
            body["providerMetadata"] = new JsonObject { ["jenova"] = new JsonObject { ["session_id"] = "session-1" } };
            options.Remove("session_id");
            body["providerOptions"] = new JsonObject { ["jenova"] = options };
        }
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("jenova"), ("Idempotency-Key", "once"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello Jenova", wire);
        Assert.Contains("session-1", wire);
        Assert.Contains("run-1", wire);
        Assert.Contains("diagnostic", wire);
        Assert.DoesNotContain("jenova-fixture", wire);
        if (route == Vercel)
            Assert.Contains(GatewayTests.ProviderProgress(wire, "jenova"), part => (string?)part["event"] == "warning" && part["raw"] is JsonObject);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Jenova_fetches_agent_artifacts_without_credentials_and_inlines_them_on_Vercel()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Jenova, "/v1/messages") => NamedSse(
                ("message_completed", """{"session_id":"new","message_id":"one","type":"external","from":{"type":"agent"}}"""),
                ("stream_ended", """{"success":true,"run_id":"r"}""")),
            (Jenova, "/v1/sessions/new/messages/one") => Auth(request, "jenova", """{"files":[{"url":"https://assets.example.com/report.pdf?sig=private-url","name":"report.pdf","format":"pdf","native":7}]}"""),
            (Assets, _) => Asset(request, "application/pdf"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Vercel, Turn(Vercel, "jenova/agent/helper", true).ToJsonString(), Key("jenova"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:application/pdf;base64,AQID", wire);
        Assert.Contains("report.pdf", wire);
        Assert.DoesNotContain("private-url", wire);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task OnlyPixAI_image_generation_and_streamed_edit_keep_raw_fields_and_inline_results()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == Assets) return Asset(request, "image/png");
            Assert.Contains(request.Path, new[] { "/v1/images/generations", "/v1/images/edits" });
            CheckAuth(request, "onlypixai");
            Assert.Equal("image/draw", (string?)request.Body!["model"]);
            Assert.Equal(Native, request.Body["opaque"]!.ToJsonString());
            Assert.Null(request.Body["stream"]);
            if (request.Path.EndsWith("edits", StringComparison.Ordinal))
                Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["image"]);
            return FixtureHost.Json("""{"images":[{"url":"https://assets.example.com/image.png?sig=private-url"}],"diagnostic":{"steps":7}}""");
        });
        using var generation = await host.PostAsync("/v1/images/generations", """
            {"model":"onlypixai/image/draw","prompt":"draw","onlypixai":{"opaque":NATIVE,"model":"wrong"}}
            """.Replace("NATIVE", Native), Key("onlypixai"));
        var generated = await Read(generation);
        Assert.Equal("AQID", (string?)generated["data"]![0]!["b64_json"]);
        Assert.Equal(7, (int?)generated["providerMetadata"]!["onlypixai"]!["diagnostic"]!["steps"]);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }, "image", "reference.png");
        form.Add(new StringContent("onlypixai/image/draw"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"opaque":NATIVE}""".Replace("NATIVE", Native)), "onlypixai");
        using var editRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/images/edits") { Content = form };
        editRequest.Headers.Add(Key("onlypixai").Item1, Key("onlypixai").Item2);
        using var edit = await host.Client.SendAsync(editRequest);
        var wire = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("private-url", wire);
    }

    [Fact]
    public async Task OnlyPixAI_speech_and_video_jobs_preserve_nested_options_and_isolate_downloads()
    {
        var videoPolls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == Assets) return Asset(request, request.Path.StartsWith("/voice", StringComparison.Ordinal) ? "audio/mpeg" : "video/mp4");
            CheckAuth(request, "onlypixai");
            switch (request.Path)
            {
                case "/v1/audio/speech":
                    Assert.Equal("voice-1", (string?)request.Body!["voice_setting"]!["voice_id"]);
                    Assert.Equal(Native, request.Body["voice_setting"]!["opaque"]!.ToJsonString());
                    return FixtureHost.Json("""{"task_id":"speech-1"}""");
                case "/v1/audio/speech/speech-1":
                    return FixtureHost.Json("""{"status":"SUCCEED","data":{"audio_url":"https://assets.example.com/voice.mp3","trace":[null,5]}}""");
                case "/v1/video/generations":
                    Assert.Equal("move", (string?)request.Body!["input"]!["prompt"]);
                    Assert.Equal(5, (int?)request.Body["parameters"]!["duration"]);
                    Assert.Equal(Native, request.Body["parameters"]!["opaque"]!.ToJsonString());
                    return FixtureHost.Json("""{"task_id":42,"status":"QUEUED","trace":"start"}""");
                case "/v1/video/generations/42":
                    return ++videoPolls == 1 ? FixtureHost.Json("""{"status":"PROCESSING","trace":"pending"}""")
                        : FixtureHost.Json("""{"status":"SUCCEED","videos":[{"url":"https://assets.example.com/clip.mp4?sig=private-url"}],"trace":"done"}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"onlypixai/audio/minimax-speech","input":"speak","voice":"voice-1","stream_format":"sse",
             "onlypixai":{"voice_setting":{"voice_id":"forged","opaque":NATIVE}}}
            """.Replace("NATIVE", Native), Key("onlypixai"));
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        using var start = await host.PostAsync("/api/videos", """
            {"model":"onlypixai/video/movie-t2v","prompt":"move","duration":5,
             "providerOptions":{"onlypixai":{"input":{"prompt":"wrong"},"parameters":{"duration":99,"opaque":NATIVE}}}}
            """.Replace("NATIVE", Native), Key("onlypixai"));
        var created = await Read(start);
        Assert.Equal("start", (string?)created["providerMetadata"]!["onlypixai"]!["trace"]);
        var operation = (string)created["operation"]!;
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key("onlypixai"));
        Assert.Contains("pending", await GatewayTests.Success(pending));
        using var done = await host.GetAsync($"/api/videos/{operation}", Key("onlypixai"));
        var result = await GatewayTests.Success(done);
        Assert.Contains("AQID", result);
        Assert.DoesNotContain("private-url", result);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddJenova().AddModelSync().AddOnlyPixAI(),
            additionalHttpClients: ["jenova", "jenova-assets", "modelsync", "onlypixai", "onlypixai-assets"]);

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"greet"}""",
            Vercel => """{"id":"chat","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"greet"}]}]}""",
            Messages => """{"messages":[{"role":"user","content":"greet"}],"max_tokens":32}""",
            _ => """{"messages":[{"role":"user","content":"greet"}]}"""
        })!.AsObject();
        body["model"] = model;
        if (route != Vercel) body["stream"] = stream;
        return body;
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", id + "-fixture");
    private static void CheckAuth(FixtureHost.UpstreamRequest request, string provider) => Assert.Equal($"Bearer {provider}-fixture", request.Headers["Authorization"]);
    private static HttpResponseMessage Auth(FixtureHost.UpstreamRequest request, string provider, string json)
    { CheckAuth(request, provider); return FixtureHost.Json(json); }
    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mediaType)
    {
        Assert.Equal(Assets, request.Host);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(request.Headers.Keys, name => name.EndsWith("-key", StringComparison.OrdinalIgnoreCase));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mediaType) } } };
    }
    private static HttpResponseMessage NamedSse(params (string Name, string Data)[] events)
        => new(HttpStatusCode.OK) { Content = new StringContent(string.Concat(events.Select(item => $"event: {item.Name}\ndata: {item.Data}\n\n")),
            new MediaTypeHeaderValue("text/event-stream")) };
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
