using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Buildprint;
using Streaik.Providers.Renderful;
using Streaik.Providers.Runtimo;

namespace Streaik.Gateway.Tests;

public sealed class BuildprintRenderfulRuntimoTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Raw = "[false,null,9007199254740993]";
    private const string BuildAgents = "/api/v1/agents", Generation = "/api/v1/generations";
    private const string RenderCatalog = """
        {"models":[{"id":"vendor/talk","type":"text-to-text"},{"id":"vendor/paint","name":"Brush","type":"text-to-image"},
        {"id":"vendor/voice","type":"text-to-audio"},{"id":"vendor/move","type":"image-to-video"},
        {"id":"vendor/stt","type":"speech-to-text"}]}
        """;
    private const string RunCatalog = """
        {"models":[{"endpoint_id":"vendor/paint/v2","metadata":{"display_name":"Paint","category":"image-to-image"}},
        {"endpoint_id":"vendor/move/v2","metadata":{"category":"text-to-video"}},
        {"endpoint_id":"vendor/../unroutable","metadata":{"category":"text-to-video"}}]}
        """;
    private static readonly (string, string) BuildKey = ("X-Buildprint-Key", "fixture-buildprint");
    private static readonly (string, string) RenderKey = ("X-Renderful-Key", "fixture-renderful");
    private static readonly (string, string) RunKey = ("X-Runtimo-Key", "fixture-runtimo");

    [Fact]
    public async Task Discovery_uses_the_native_catalogs_and_only_advertises_runnable_modalities()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.buildprint.ai", BuildAgents + "?limit=100") => FixtureHost.Json("""{"items":[{"id":"one","title":"First"}],"cursor":"opaque&/1","isDone":false}"""),
            ("api.buildprint.ai", BuildAgents + "?limit=100&cursor=opaque%26%2F1") => FixtureHost.Json("""{"items":[{"id":"two"},{"id":"one"}],"isDone":true}"""),
            ("api.renderful.ai", "/api/v1/models") => FixtureHost.Json(RenderCatalog),
            ("alpha.rest.runtimo.com", "/v1/models?limit=10000") => FixtureHost.Json(RunCatalog),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", BuildKey, RenderKey, RunKey);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Contains("buildprint/agents/start", models.Keys);
        Assert.Equal("First", (string?)models["buildprint/one"]!["name"]);
        Assert.Contains("buildprint/two", models.Keys);
        Assert.Equal("speech", (string?)models["renderful/vendor/voice"]!["type"]);
        Assert.Equal("image", (string?)models["renderful/vendor/paint"]!["type"]);
        Assert.DoesNotContain("renderful/vendor/stt", models.Keys);
        Assert.Equal("image", (string?)models["runtimo/vendor/paint/v2"]!["type"]);
        Assert.Equal("video", (string?)models["runtimo/vendor/move/v2"]!["type"]);
        Assert.DoesNotContain("runtimo/vendor/../unroutable", models.Keys);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.StartsWith("Bearer fixture-", r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Chat, true)]
    [InlineData(Web, true)]
    public async Task Buildprint_emits_one_receipt_with_scoped_native_metadata(string route, bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(("api.buildprint.ai", BuildAgents, "POST"), (r.Host, r.Path, r.Method));
            Assert.Equal("Bearer fixture-buildprint", r.Headers["Authorization"]);
            Assert.Equal("app-1", (string?)r.Body!["appId"]);
            Assert.Equal("new user turn", (string?)r.Body["prompt"]);
            Assert.Equal(Raw, r.Body["future"]!.ToJsonString());
            Assert.False(r.Body.AsObject().ContainsKey("authorization"));
            return FixtureHost.Json($$"""{"agentId":"agent-1","receipt":{"future":{{Raw}}},"apiKey":"fixture-buildprint"}""");
        });
        using var response = await host.PostAsync(route, Turn(route, "buildprint/agents/start", "buildprint",
            $$"""{"appId":"app-1","future":{{Raw}},"authorization":"ignored"}""", stream), BuildKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent-1", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("fixture-buildprint", wire);
        if (route is Responses or Messages or Web) Assert.Contains("buildprint_start_agent", wire);
        if (route == Web) Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Buildprint_message_uses_the_native_prompt_only_and_rejects_local_tools()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(BuildAgents + "/agent-1/messages", r.Path);
            Assert.Equal("""{"prompt":"override"}""", r.Body!.ToJsonString());
            return FixtureHost.Json("""{"accepted":true}""");
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"buildprint/agent-1","input":"original","buildprint":{"prompt":"override","future":[null,true]}}
            """, BuildKey);
        Assert.True((bool)(await Body(response))["providerMetadata"]!["buildprint"]!["accepted"]!);
        using var rejected = await host.PostAsync(Responses, """
            {"model":"buildprint/agent-1","input":"original","tools":[{"type":"function","name":"test","parameters":{"type":"object"}}]}
            """, BuildKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var missing = await host.PostAsync(Responses, """{"model":"buildprint/agents/start","input":"original"}""", BuildKey);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Web, true)]
    public async Task Renderful_uses_compatible_chat_JSON_and_SSE_not_the_media_job_payload(string route, bool stream)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/api/v1/models") return FixtureHost.Json(RenderCatalog);
            Assert.Equal(("api.renderful.ai", Generation, "POST"), (r.Host, r.Path, r.Method));
            Assert.Equal("vendor/talk", (string?)r.Body!["model"]);
            Assert.Equal("new user turn", (string?)r.Body["messages"]!.AsArray().Last()!["content"]);
            Assert.Equal(Raw, r.Body["future"]!.ToJsonString());
            Assert.False(r.Body.AsObject().ContainsKey("type"));
            if ((bool?)r.Body["stream"] == true)
                return new(HttpStatusCode.OK) { Content = new StringContent("data: " + $$"""
                    {"id":"chat-1","object":"chat.completion.chunk","created":42,"model":"vendor/talk","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"future":{{Raw}}}
                    """ + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
            return FixtureHost.Json($$"""
                {"id":"chat-1","object":"chat.completion","created":42,"model":"vendor/talk","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future":{{Raw}},"api_key":"fixture-renderful"}
                """);
        });
        using var response = await host.PostAsync(route, Turn(route, "renderful/vendor/talk", "renderful", $$"""{"future":{{Raw}}}""", stream), RenderKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("fixture-renderful", wire);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Renderful_queues_images_and_speech_and_redacts_private_delivery_urls()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.renderful.ai", Generation) => FixtureHost.Json(r.Body!["type"]!.GetValue<string>() == "text-to-audio"
                ? """{"id":"speech","status":"queued"}""" : """{"id":"image","status":"queued"}"""),
            ("api.renderful.ai", Generation + "/image") => FixtureHost.Json($$"""
                {"id":"image","status":"completed","outputs":["https://media.example/one.png?sig=private","https://media.example/two.png?sig=private"],"future":{{Raw}}}
                """),
            ("api.renderful.ai", Generation + "/speech") => FixtureHost.Json($$"""
                {"id":"speech","status":"completed","output":"https://media.example/voice.mp3?sig=private","future":{{Raw}}}
                """),
            ("media.example", _) => Asset(r, r.Path.Contains(".mp3", StringComparison.Ordinal) ? "audio/mpeg" : "image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", $$$$"""
            {"model":"renderful/vendor/paint","prompt":"draw","stream":true,"n":2,"renderful":{"future":{{{{Raw}}}},"model":"wrong"}}
            """, RenderKey);
        var frames = await GatewayTests.Success(image);
        Assert.Equal(2, frames.Split('\n').Count(line => line == "event: image_generation.completed"));
        Assert.Contains("9007199254740993", frames);
        Assert.DoesNotContain("sig=private", frames);
        using var speech = await host.PostAsync("/api/speech", $$$$"""
            {"model":"renderful/vendor/voice","text":"say it","voice":"v","providerOptions":{"renderful":{"future":{{{{Raw}}}}}}}
            """, RenderKey);
        var spoken = await Body(speech);
        Assert.Equal("AQID", (string?)spoken["audio"]!["base64"]);
        Assert.Equal(Raw, spoken["providerMetadata"]!["renderful"]!["future"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", spoken.ToJsonString());
        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"renderful/vendor/voice","input":"say it","voice":"v","stream_format":"sse"}
            """, RenderKey);
        var audioEvents = await GatewayTests.Success(sse);
        Assert.Contains("speech.audio.delta", audioEvents);
        Assert.Contains("speech.audio.done", audioEvents);
        var submitted = host.Requests.Where(r => r.Path == Generation).ToArray();
        Assert.Equal("vendor/paint", (string?)submitted[0].Body!["model"]);
        Assert.Equal(Raw, submitted[0].Body!["future"]!.ToJsonString());
        Assert.Equal("v", (string?)submitted[1].Body!["voice_id"]);
        Assert.Equal(Raw, submitted[1].Body!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task Renderful_video_translates_pending_completed_and_failed_jobs()
    {
        var checks = 0;
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.renderful.ai", Generation) => FixtureHost.Json("""{"id":"vid-1","status":"queued","future":{"phase":0}}"""),
            ("api.renderful.ai", Generation + "/vid-1") => FixtureHost.Json(++checks switch
            {
                1 => """{"status":"running","progress":0.25}""",
                2 => """{"status":"completed","output":"https://media.example/movie.webm?sig=private","future":[null,true]}""",
                _ => """{"status":"failed","error":"Failed for fixture-renderful"}"""
            }),
            ("media.example", _) => Asset(r, "video/webm"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var started = await host.PostAsync("/api/videos", """
            {"model":"renderful/vendor/move","prompt":"move","duration":5,"providerOptions":{"renderful":{"image_url":"https://images.example/reference.png","future":[null,true]}}}
            """, RenderKey);
        var start = await Body(started);
        var route = "/api/videos/" + (string?)start["operation"];
        using var pending = await host.GetAsync(route, RenderKey);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var complete = await host.GetAsync(route, RenderKey);
        var status = await Body(complete);
        Assert.Equal("video/webm", (string?)status["videos"]![0]!["mediaType"]);
        Assert.Equal("renderful/vendor/move", (string?)status["response"]!["modelId"]);
        Assert.DoesNotContain("sig=private", status.ToJsonString());
        using var failed = await host.GetAsync(route, RenderKey);
        var failure = await Body(failed);
        Assert.Equal("error", (string?)failure["status"]);
        Assert.DoesNotContain("fixture-renderful", failure.ToJsonString());
        var submit = Assert.Single(host.Requests, r => r.Method == "POST").Body!;
        Assert.Equal(5, (int?)submit["duration"]);
        Assert.Equal("https://images.example/reference.png", (string?)submit["image_url"]);
    }

    [Fact]
    public async Task Runtimo_edits_reference_images_and_preserves_nested_options_and_completion_events()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(("alpha.rest.runtimo.com", "/v1/models/vendor/paint/v2/call", "POST"), (r.Host, r.Path, r.Method));
            Assert.Equal("Bearer fixture-runtimo", r.Headers["Authorization"]);
            Assert.Equal("edit", (string?)r.Body!["input"]!["prompt"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)r.Body["input"]!["image_url"]);
            Assert.Equal(Raw, r.Body["input"]!["future"]!.ToJsonString());
            Assert.True(r.Body.AsObject().ContainsKey("experimental"));
            Assert.Null(r.Body["experimental"]);
            return FixtureHost.Json($$"""{"images":[{"b64_json":"AQID"},"data:image/png;base64,BAUG"],"trace":{{Raw}}}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", $$$$"""
            {"model":"runtimo/vendor/paint/v2","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true,
             "runtimo":{"input":{"future":{{{{Raw}}}},"prompt":"wrong","image_url":"wrong"},"experimental":null}}
            """, RunKey);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(2, wire.Split('\n').Count(line => line == "event: image_edit.completed"));
        Assert.Contains("9007199254740993", wire);
        Assert.Contains("\"b64_json\":\"AQID\"", wire);
        Assert.Contains("\"b64_json\":\"BAUG\"", wire);
        Assert.Contains("[inline media]", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Runtimo_resolves_dynamic_image_models_on_the_chat_route()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models?limit=10000" => FixtureHost.Json(RunCatalog),
            "/v1/models/vendor/paint/v2/call" => FixtureHost.Json($$"""{"image":"AQID","future":{{Raw}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Web, Turn(Web, "runtimo/vendor/paint/v2", "runtimo", "{}", true), RunKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:image/png;base64,AQID", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Runtimo_video_result_is_credential_bound_expires_and_never_reruns_inference()
    {
        var clock = new TestClock();
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("alpha.rest.runtimo.com", "/v1/models/vendor/move/v2/call") => FixtureHost.Json($$$$"""
                {"video":{"video":{"download_url":"https://media.example/movie.mp4?sig=private"}},"trace":{{{{Raw}}}},"accessToken":"fixture-runtimo"}
                """),
            ("media.example", _) => Asset(r, "video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        }, services => services.AddSingleton<TimeProvider>(clock));
        using var started = await host.PostAsync("/api/videos", """
            {"model":"runtimo/vendor/move/v2","prompt":"move","providerOptions":{"runtimo":{"input":{"duration":5}}}}
            """, RunKey);
        var start = await Body(started);
        Assert.DoesNotContain("sig=private", start.ToJsonString());
        var route = "/api/videos/" + (string?)start["operation"];
        using var crossKey = await host.GetAsync(route, (RunKey.Item1, "another-key"));
        Assert.Equal(HttpStatusCode.NotFound, crossKey.StatusCode);
        for (var i = 0; i < 2; i++)
        {
            using var response = await host.GetAsync(route, RunKey);
            var video = await Body(response);
            Assert.Equal("completed", (string?)video["status"]);
            Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
            Assert.Equal(Raw, video["providerMetadata"]!["runtimo"]!["body"]!["trace"]!.ToJsonString());
            Assert.DoesNotContain("sig=private", video.ToJsonString());
            Assert.DoesNotContain("fixture-runtimo", video.ToJsonString());
        }
        clock.Advance(TimeSpan.FromMinutes(11));
        using var expired = await host.GetAsync(route, RunKey);
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal(5, (int?)Assert.Single(host.Requests, r => r.Method == "POST").Body!["input"]!["duration"]);
    }

    private static string Turn(string route, string model, string provider, string options, bool stream)
    {
        var body = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (route == Responses) body["input"] = "new user turn";
        else if (route == Web) body["messages"] = JsonNode.Parse("""
            [{"id":"m","role":"user","parts":[{"type":"text","text":"new user turn"}]}]
            """);
        else body["messages"] = JsonNode.Parse("""
            [{"role":"user","content":"old user turn"},{"role":"assistant","content":"old reply"},{"role":"user","content":"new user turn"}]
            """);
        if (route == Messages) body["max_tokens"] = 32;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else body[provider] = JsonNode.Parse(options);
        return body.ToJsonString();
    }

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, Action<IServiceCollection>? extra = null)
        => FixtureHost.StartAsync(upstream, configure: services =>
        {
            extra?.Invoke(services);
            services.AddBuildprint().AddRenderful().AddRuntimo().AddStreaikReferences();
        }, additionalHttpClients: ["buildprint", "renderful", "renderful-assets", "runtimo", "runtimo-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan span) => now += span;
    }
}
