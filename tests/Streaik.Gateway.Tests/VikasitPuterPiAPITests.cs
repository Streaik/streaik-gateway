using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class VikasitPuterPiAPITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Pi = "api.piapi.ai", Puter = "api.puter.com", Vikasit = "vikasit.ai", Assets = "assets.example.com";
    private const string TaskEndpoint = "/api/v1/task";
    private const string Opaque = """{"next":[null,false,{"value":12345678901234567890.12345}]}""";

    [Fact]
    public async Task Discovery_preserves_native_ids_types_and_per_token_pricing()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Vikasit, "/zen/v1/models") => AuthJson(request, "vikasit", """
                {"data":[{"id":"vendor/Text","name":"Vikasit Text","limit":{"context":65536,"output":4096},
                 "cost":{"input":1.5,"output":3,"cacheRead":0.25}}]}
                """),
            (Puter, "/puterai/chat/models/details") when !request.Headers.ContainsKey("Authorization") && !request.Headers.ContainsKey("X-API-Key")
                => FixtureHost.Json("""{"models":[{"puterId":"vendor/Text-V2","id":"Text V2","provider":"owner"},{"id":"without-puter-id"}]}"""),
            (Pi, "/v1/models") => AuthJson(request, "piapi", """
                {"data":[{"id":"vendor/Text"},{"id":"Qubico/flux1-dev"},{"id":"Qubico/veo3"},{"id":"Qubico/f5-tts"},
                 {"id":"whisper"},{"id":"embed-v3"},{"id":"rerank-v3"}]}
                """),
            _ => throw new InvalidOperationException($"Unexpected route: {request.Host}{request.Path}")
        });
        using var response = await host.GetAsync("/v1/models", Key("vikasit"), Key("puter"), Key("piapi"));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        var text = models["vikasit/vendor/Text"]!;
        Assert.Equal("Vikasit Text", (string?)text["name"]);
        Assert.Equal(65536, (int?)text["context_window"]);
        Assert.Equal(4096, (int?)text["max_tokens"]);
        Assert.Equal(0.0000015m, (decimal?)text["pricing"]!["input"]);
        Assert.Equal(0.000003m, (decimal?)text["pricing"]!["output"]);
        Assert.Equal(0.00000025m, (decimal?)text["pricing"]!["input_cache_read"]);
        Assert.Equal("Text V2", (string?)models["puter/vendor/Text-V2"]!["name"]);
        Assert.Equal("owner", (string?)models["puter/vendor/Text-V2"]!["owned_by"]);
        Assert.Equal("language", (string?)models["piapi/vendor/Text"]!["type"]);
        Assert.Equal("image", (string?)models["piapi/Qubico/flux1-dev"]!["type"]);
        Assert.Equal("video", (string?)models["piapi/Qubico/veo3"]!["type"]);
        Assert.Equal("speech", (string?)models["piapi/Qubico/f5-tts"]!["type"]);
        Assert.Equal(6, models.Count);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("vikasit", Chat, false)]
    [InlineData("vikasit", Messages, true)]
    [InlineData("vikasit", Responses, true)]
    [InlineData("vikasit", Vercel, true)]
    [InlineData("puter", Chat, true)]
    [InlineData("puter", Messages, false)]
    [InlineData("puter", Messages, true)]
    [InlineData("puter", Responses, false)]
    [InlineData("puter", Vercel, true)]
    [InlineData("piapi", Chat, false)]
    [InlineData("piapi", Responses, true)]
    [InlineData("piapi", Messages, false)]
    [InlineData("piapi", Vercel, true)]
    public async Task Text_adapters_keep_extensions_and_use_expected_native_paths(string provider, string route, bool stream)
    {
        var nativeMessages = provider == "puter" && route == Messages;
        await using var host = await Start(request =>
        {
            Assert.Equal(provider switch { "vikasit" => Vikasit, "puter" => Puter, _ => Pi }, request.Host);
            Assert.Equal(provider switch
            {
                "vikasit" => "/zen" + Chat,
                "puter" when nativeMessages => "/puterai/anthropic/v1/messages",
                "puter" => "/puterai/openai" + Chat,
                _ => Chat
            }, request.Path);
            AssertAuth(request, provider);
            if (nativeMessages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal("vendor/Text", (string?)request.Body!["model"]);
            Assert.Equal(stream, request.Stream);
            Assert.Equal(Opaque, request.Body["opaque"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body[provider]);
            return FixtureHost.Reply(request with { Path = nativeMessages ? Messages : Chat });
        });
        var body = GatewayTests.Request(route, provider + "/vendor/Text", stream);
        var options = JsonNode.Parse("""{"model":"forged","stream":false,"authorization":"forged","opaque":OPAQUE}""".Replace("OPAQUE", Opaque));
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route is Chat or Vercel) Assert.Contains("future_response", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Image_jobs_support_generation_and_streamed_edits_and_sanitize_native_results()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == Assets) return Asset(request, "image/png");
            AssertAuth(request, "piapi");
            if (request.Path == TaskEndpoint + "/img-1") return FixtureHost.Json("""
                {"data":{"task_id":"img-1","status":"Completed","output":{"image_urls":["https://assets.example.com/image.png?sig=private-url"]},
                 "future":{"steps":[null,4]},"api_key":"piapi-fixture"}}
                """);
            Assert.Equal(TaskEndpoint, request.Path);
            var body = request.Body!;
            Assert.Equal("Qubico/flux1-dev", (string?)body["model"]);
            Assert.Equal(Opaque, body["input"]!["opaque"]!.ToJsonString());
            Assert.Null(body["stream"]);
            Assert.Null(body["input"]!["model"]);
            if ((string?)body["task_type"] == "img2img")
            {
                Assert.Equal("data:image/png;base64,AQID", (string?)body["input"]!["image_urls"]![0]);
                Assert.Equal("data:image/png;base64,BAUG", (string?)body["input"]!["mask"]);
                return FixtureHost.Json("""{"data":{"status":"success","output":{"image_url":"AQID"},"future":"edit-trace"}}""");
            }
            Assert.Equal("custom-image", (string?)body["task_type"]);
            Assert.Equal(false, (bool?)body["config"]!["keep"]);
            Assert.Equal(256, (int?)body["input"]!["width"]);
            Assert.Equal(512, (int?)body["input"]!["height"]);
            return FixtureHost.Json("""{"data":{"task_id":"img-1","status":"pending","future":"start"}}""");
        });
        using var generation = await host.PostAsync("/v1/images/generations", """
            {"model":"piapi/Qubico/flux1-dev","prompt":"draw","size":"256x512",
             "piapi":{"model":"wrong","stream":true,"task_type":"custom-image","input":{"opaque":OPAQUE,"model":"wrong"},"config":{"keep":false}}}
            """.Replace("OPAQUE", Opaque), Key("piapi"));
        var wire = await GatewayTests.Success(generation);
        var image = JsonNode.Parse(wire)!;
        Assert.Equal("AQID", (string?)image["data"]![0]!["b64_json"]);
        var metadata = image["providerMetadata"]!["piapi"]!;
        Assert.Equal("start", (string?)metadata["create"]!["data"]!["future"]);
        Assert.Equal(4, (int?)metadata["result"]!["data"]!["future"]!["steps"]![1]);
        Assert.DoesNotContain("private-url", wire);
        Assert.DoesNotContain("piapi-fixture", wire);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "reference.png");
        form.Add(new ByteArrayContent([4, 5, 6]) { Headers = { ContentType = new("image/png") } }, "mask", "mask.png");
        form.Add(new StringContent("piapi/Qubico/flux1-dev"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"input":{"opaque":OPAQUE}}""".Replace("OPAQUE", Opaque)), "piapi");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/edits") { Content = form };
        request.Headers.Add("X-PiAPI-Key", "piapi-fixture");
        using var edit = await host.Client.SendAsync(request);
        var events = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", events);
        Assert.Contains("edit-trace", events);
        Assert.Contains("AQID", events);
    }

    [Fact]
    public async Task Vercel_images_map_convenience_fields_without_losing_PiAPI_options()
    {
        await using var host = await Start(request =>
        {
            AssertAuth(request, "piapi");
            Assert.Equal(TaskEndpoint, request.Path);
            var input = request.Body!["input"]!;
            Assert.Equal("4:3", (string?)input["aspect_ratio"]);
            Assert.Equal(42, (int?)input["seed"]);
            Assert.Equal(Opaque, input["opaque"]!.ToJsonString());
            return FixtureHost.Json("""{"data":{"status":"completed","output":{"images":["data:image/png;base64,AQID"]},"future":[null,5]}}""");
        });
        using var response = await host.PostAsync("/api/images", """
            {"model":"piapi/Qubico/flux1-dev","prompt":"draw","seed":42,"aspectRatio":"4:3",
             "providerOptions":{"piapi":{"input":{"opaque":OPAQUE}}}}
            """.Replace("OPAQUE", Opaque), Key("piapi"));
        var body = await Read(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)body["images"]![0]);
        Assert.Equal(5, (int?)body["providerMetadata"]!["piapi"]!["result"]!["data"]!["future"]![1]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/api/speech")]
    [InlineData("/v1/audio/speech")]
    public async Task Speech_supports_Vercel_JSON_and_OpenAI_SSE(string route)
    {
        await using var host = await Start(request =>
        {
            AssertAuth(request, "piapi");
            Assert.Equal(TaskEndpoint, request.Path);
            Assert.Equal("zero-shot", (string?)request.Body!["task_type"]);
            Assert.Equal("speak", (string?)request.Body["input"]!["gen_text"]);
            Assert.Equal("voice-1", (string?)request.Body["input"]!["voice"]);
            Assert.Equal(Opaque, request.Body["input"]!["opaque"]!.ToJsonString());
            return FixtureHost.Json("""{"data":{"status":"succeeded","task_result":{"task_output":{"audio_url":"data:audio/mpeg;base64,AQID"}},"trace":{"credits":2}}}""");
        });
        var body = (route == "/api/speech" ? """
            {"model":"piapi/Qubico/f5-tts","text":"speak","voice":"voice-1","providerOptions":{"piapi":{"input":{"opaque":OPAQUE}}}}
            """ : """
            {"model":"piapi/Qubico/f5-tts","input":"speak","voice":"voice-1","stream_format":"sse","piapi":{"input":{"opaque":OPAQUE}}}
            """).Replace("OPAQUE", Opaque);
        using var response = await host.PostAsync(route, body, Key("piapi"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        if (route == "/api/speech") Assert.Equal(2, (int?)JsonNode.Parse(wire)!["providerMetadata"]!["piapi"]!["result"]!["data"]!["trace"]!["credits"]);
        else Assert.Contains("speech.audio.done", wire);
    }

    [Fact]
    public async Task Video_polls_existing_operations_and_downloads_completed_assets_without_credentials()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == Assets) return Asset(request, "video/mp4");
            AssertAuth(request, "piapi");
            if (request.Path == TaskEndpoint + "/video-1") return ++polls switch
            {
                1 => FixtureHost.Json("""{"data":{"task_id":"video-1","status":"processing","progress":25}}"""),
                2 => FixtureHost.Json("""{"data":{"task_id":"video-1","status":"success","output":{"videos":["https://assets.example.com/clip.mp4?sig=private-url"]}}}"""),
                _ => FixtureHost.Json("""{"data":{"task_id":"video-1","status":"failed","error":{"message":"could not render"}}}""")
            };
            Assert.Equal(TaskEndpoint, request.Path);
            Assert.Equal("txt2video", (string?)request.Body!["task_type"]);
            Assert.Equal("first_last_frames", (string?)request.Body["input"]!["mode"]);
            Assert.Equal("https://assets.example.com/first.png", (string?)request.Body["input"]!["image_urls"]![0]);
            Assert.Equal(Opaque, request.Body["input"]!["opaque"]!.ToJsonString());
            return FixtureHost.Json("""{"data":{"task_id":"video-1","status":"pending","extra":[null,1]}}""");
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"piapi/Qubico/veo3","prompt":"move","frameImages":[{"frameType":"first_frame","image":{"type":"url","url":"https://assets.example.com/first.png"}}],
             "providerOptions":{"piapi":{"input":{"opaque":OPAQUE}}}}
            """.Replace("OPAQUE", Opaque), Key("piapi"));
        var created = await Read(start);
        Assert.Equal(1, (int?)created["providerMetadata"]!["piapi"]!["task"]!["data"]!["extra"]![1]);
        var operation = (string)created["operation"]!;
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key("piapi"));
        var waiting = await Read(pending);
        Assert.Equal("pending", (string?)waiting["status"]);
        Assert.Equal(25, (int?)waiting["providerMetadata"]!["piapi"]!["task"]!["data"]!["progress"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key("piapi"));
        var done = await GatewayTests.Success(completed);
        Assert.Equal("AQID", (string?)JsonNode.Parse(done)!["videos"]![0]!["data"]);
        Assert.DoesNotContain("private-url", done);
        using var failure = await host.GetAsync($"/api/videos/{operation}", Key("piapi"));
        Assert.Equal("error", (string?)(await Read(failure))["status"]);
        using var invalid = await host.GetAsync("/api/videos/piapi/pav1_bad", Key("piapi"));
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(3, polls);
    }

    private static void AssertAuth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal("Bearer " + Key(provider).Item2, request.Headers["Authorization"]);
        if (provider == "piapi") Assert.Equal(Key(provider).Item2, request.Headers["X-API-Key"]);
    }

    private static HttpResponseMessage AuthJson(FixtureHost.UpstreamRequest request, string provider, string json)
    {
        AssertAuth(request, provider);
        return FixtureHost.Json(json);
    }

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string contentType)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("X-API-Key"));
        Assert.False(request.Headers.ContainsKey("X-PiAPI-Key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } } };
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"{id}-fixture");
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddVikasit().AddPuter().AddPiAPI(),
            additionalHttpClients: ["vikasit", "puter", "piapi", "piapi-assets"]);
}
