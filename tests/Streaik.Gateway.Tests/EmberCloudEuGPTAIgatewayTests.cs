using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class EmberCloudEuGPTAIgatewayTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private static readonly (string, string) Ember = ("X-EmberCloud-Key", "ember-fixture");
    private static readonly (string, string) Eu = ("X-EuGPT-Key", "eugpt-fixture");
    private static readonly (string, string) Ai = ("X-AIgateway-Key", "aigateway-fixture");

    [Fact]
    public async Task Model_directory_preserves_native_ids_limits_prices_and_modalities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.embercloud.ai" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Chat","name":"Ember chat","context_length":131072,"max_output_length":8192,
                  "pricing":{"prompt":"0.000001","completion":"0.000003"}}]}
                """),
            "api.aigateway.sh" => Catalog(),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(unconfigured))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Ember, Eu, Ai);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        var ember = models["embercloud/vendor/Chat"]!;
        Assert.Equal(131072, (int?)ember["context_window"]);
        Assert.Equal(8192, (int?)ember["max_tokens"]);
        Assert.Equal(0.000003m, Price(ember, "output"));
        Assert.Equal(7, models.Keys.Count(id => id.StartsWith("eugpt/", StringComparison.Ordinal)));
        Assert.Equal(128000, (int?)models["eugpt/gpt-oss-120b"]!["context_window"]);
        Assert.Equal("image", (string?)models["aigateway/vendor/picture"]!["type"]);
        Assert.Equal("transcription", (string?)models["aigateway/vendor/listener"]!["type"]);
        Assert.Equal("video", (string?)models["aigateway/vendor/movie"]!["type"]);
        Assert.Equal(0.000002m, Price(models["aigateway/vendor/Chat"]!, "input"));
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal("Bearer ember-fixture", Assert.Single(host.Requests, r => r.Host == "api.embercloud.ai").Headers["Authorization"]);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "api.aigateway.sh").Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("embercloud", Chat, false)]
    [InlineData("embercloud", Chat, true)]
    [InlineData("embercloud", Responses, true)]
    [InlineData("embercloud", Messages, false)]
    [InlineData("embercloud", Web, true)]
    [InlineData("eugpt", Responses, false)]
    [InlineData("eugpt", Responses, true)]
    [InlineData("eugpt", Chat, false)]
    [InlineData("eugpt", Messages, true)]
    [InlineData("eugpt", Web, true)]
    [InlineData("aigateway", Chat, false)]
    [InlineData("aigateway", Chat, true)]
    [InlineData("aigateway", Responses, true)]
    [InlineData("aigateway", Messages, false)]
    [InlineData("aigateway", Web, true)]
    public async Task Text_routes_use_the_native_protocol_and_keep_provider_options(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/models" && request.Host == "api.aigateway.sh" ? Catalog() : FixtureHost.Reply(request));
        var (key, domain, native) = provider switch
        {
            "embercloud" => (Ember, "api.embercloud.ai", Chat), "eugpt" => (Eu, "chat.eugpt.ai", Responses), _ => (Ai, "api.aigateway.sh", Chat)
        };
        var request = GatewayTests.Request(route, $"{provider}/vendor/Chat", stream);
        var options = JsonNode.Parse("""{"native_option":{"items":[0,false,null]},"model":"ignored","stream":false}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), key, ("X-Unrelated-Key", "not-for-this-provider"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal((domain, native), (sent.Host, sent.Path));
        Assert.Equal($"Bearer {key.Item2}", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-Unrelated-Key"));
        Assert.Equal("vendor/Chat", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["native_option"]!["items"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Equal(stream, sent.Stream);
    }

    [Fact]
    public async Task AIgateway_embeddings_preserve_native_usage_metadata_and_canonical_input()
    {
        await using var host = await Start(request =>
        {
            AssertAI(request, "/v1/embeddings");
            Assert.Equal("vendor/vector", (string?)request.Body!["model"]);
            Assert.Equal("[\"one\"]", request.Body["input"]!.ToJsonString());
            Assert.Equal("[0,false,null]", request.Body["native"]!["items"]!.ToJsonString());
            var reply = FixtureHost.Json("""
                {"object":"list","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{"items":[false,null]}}
                """);
            reply.Headers.Add("x-request-id", "embed-fixture");
            reply.Headers.Add("Set-Cookie", "private-fixture");
            return reply;
        });
        using var response = await host.PostAsync("/api/embeddings", """
            {"model":"aigateway/vendor/vector","values":["one"],"providerOptions":{"aigateway":{"input":"wrong","native":{"items":[0,false,null]}}}}
            """, Ai);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("diagnostics", wire);
        Assert.Contains("embed-fixture", wire);
        Assert.DoesNotContain("private-fixture", wire);
    }

    [Fact]
    public async Task AIgateway_images_support_inline_output_downloads_multipart_and_stream_completion()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return Asset(request, "image/png");
            if (request.Path == "/v1/models") return Catalog();
            if (request.Path == "/v1/images/edits")
            {
                AssertAI(request, "/v1/images/edits");
                Assert.Contains("name=image; filename=source.png", request.RawBody);
                Assert.Contains("name=mask; filename=mask.png", request.RawBody);
                Assert.Contains("vendor/picture", request.RawBody);
                return FixtureHost.Json("""{"created":123,"data":[{"b64_json":"AQID","quality_metrics":[false,null]}]}""");
            }
            AssertAI(request, "/v1/images/generations");
            Assert.Equal("b64_json", (string?)request.Body!["response_format"]);
            Assert.Null(request.Body["stream"]);
            return FixtureHost.Json("""
                {"created":123,"data":[{"url":"https://assets.example/render.png?sig=private-fixture","trace":{"items":[false,null,0]}}],
                 "debug":{"delivery":"https://assets.example/render.png?sig=private-fixture","api_key":"aigateway-fixture"}}
                """);
        });
        using var image = await host.PostAsync("/api/images", """
            {"model":"aigateway/vendor/picture","prompt":"draw","providerOptions":{"aigateway":{"model":"wrong","future":{"flag":false}}}}
            """, Ai);
        var wire = await GatewayTests.Success(image);
        Assert.Contains("AQID", wire);
        Assert.Contains("[false,null,0]", wire);
        Assert.DoesNotContain("private-fixture", wire);
        Assert.DoesNotContain(Ai.Item2, wire);
        var first = host.Requests.First();
        Assert.Equal("vendor/picture", (string?)first.Body!["model"]);
        Assert.Equal(false, (bool?)first.Body["future"]!["flag"]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("aigateway/vendor/picture"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(Bytes("image/png"), "image", "source.png");
        form.Add(Bytes("image/png"), "mask", "mask.png");
        using var edit = await host.PostFormAsync("/v1/images/edits", form, Ai);
        var edited = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", edited);
        Assert.Contains("quality_metrics", edited);

        using var viaChat = await host.PostAsync(Web, """
            {"model":"aigateway/vendor/picture","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"draw"}]}]}
            """, Ai);
        Assert.Contains("AQID", await GatewayTests.Success(viaChat));
    }

    [Fact]
    public async Task AIgateway_speech_and_transcription_use_buffered_upstream_transports_and_keep_metadata()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/audio/speech")
            {
                AssertAI(request, "/v1/audio/speech");
                Assert.Equal("vendor/voice", (string?)request.Body!["model"]);
                Assert.Null(request.Body["stream_format"]);
                var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = Bytes("audio/mpeg") };
                reply.Headers.Add("x-request-id", "speech-fixture");
                return reply;
            }
            AssertAI(request, "/v1/audio/transcriptions");
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("vendor/listener", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            return FixtureHost.Json("""
                {"text":"hello","language":"en","duration":1,"segments":[{"text":"hello","start":0,"end":1,"speaker":"s1"}],"native":{"items":[false,null]}}
                """);
        });
        using var speech = await host.PostAsync("/api/speech/stream", """
            {"model":"aigateway/vendor/voice","text":[{"type":"text","text":"hello"}]}
            """, Ai);
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("AQID", audio);
        Assert.Contains("speech-fixture", audio);
        using var nativeSpeech = await host.PostAsync("/v1/audio/speech", """
            {"model":"aigateway/vendor/voice","input":"hello","stream_format":"sse"}
            """, Ai);
        Assert.Contains("speech.audio.done", await GatewayTests.Success(nativeSpeech));

        using var sdk = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"aigateway/vendor/listener","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Ai);
        var stream = await GatewayTests.Success(sdk);
        Assert.Contains("hello", stream);
        Assert.Contains("\"speaker\":\"s1\"", stream);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("aigateway/vendor/listener"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(Bytes("audio/wav"), "file", "recording.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Ai);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
    }

    [Fact]
    public async Task AIgateway_video_keeps_job_metadata_without_exposing_asset_urls_or_credentials()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return Asset(request, "video/webm");
            if (request.Path == "/v1/videos/generations")
            {
                AssertAI(request, "/v1/videos/generations");
                Assert.Equal("vendor/movie", (string?)request.Body!["model"]);
                Assert.Equal("16:9", (string?)request.Body["aspect_ratio"]);
                Assert.Equal("[false,null]", request.Body["future"]!.ToJsonString());
                return FixtureHost.Json("""{"id":"part 1","status":"queued","info":{"steps":[null,1]}}""");
            }
            AssertAI(request, "/v1/jobs/part%201");
            return Interlocked.Increment(ref polls) == 1 ? FixtureHost.Json("""{"status":"running","progress":25}""") : FixtureHost.Json("""
                {"status":"completed","result":{"file_url":"https://assets.example/movie.webm?sig=private-fixture","metadata":{"native":[false,0,null]}},
                 "debug":{"api_key":"aigateway-fixture","echo":"https://assets.example/movie.webm?sig=private-fixture"}}
                """);
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"aigateway/vendor/movie","prompt":"animate","aspectRatio":"16:9","providerOptions":{"aigateway":{"future":[false,null],"model":"wrong"}}}
            """, Ai);
        var queued = await Body(start);
        Assert.Equal("[null,1]", queued["providerMetadata"]!["aigateway"]!["info"]!["steps"]!.ToJsonString());
        var status = $"/api/videos/{(string?)queued["operation"]}";
        using var mismatched = await host.GetAsync(status, (Ai.Item1, "another-key"));
        Assert.False(mismatched.IsSuccessStatusCode);
        Assert.Equal(0, polls);
        using var pending = await host.GetAsync(status, Ai);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var done = await host.GetAsync(status, Ai);
        var wire = await GatewayTests.Success(done);
        var video = JsonNode.Parse(wire)!;
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)video["videos"]![0]!["mediaType"]);
        Assert.Equal("[false,0,null]", video["providerMetadata"]!["aigateway"]!["result"]!["metadata"]!["native"]!.ToJsonString());
        Assert.DoesNotContain("private-fixture", wire);
        Assert.DoesNotContain(Ai.Item2, wire);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), emberCloudEuGPTAIgateway: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static decimal Price(JsonNode model, string field) => decimal.Parse(model["pricing"]![field]!.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static HttpResponseMessage Catalog() => FixtureHost.Json("""
        {"data":[{"id":"vendor/Chat","type":"chat","context_window":65536,"pricing":{"input_per_million":"2","output_per_million":4}},
                 {"id":"vendor/picture","type":"image"},{"id":"vendor/listener","modality":"speech-to-text"},{"id":"vendor/movie","type":"video"}]}
        """);

    private static void AssertAI(FixtureHost.UpstreamRequest request, string path)
    {
        Assert.Equal(("api.aigateway.sh", path), (request.Host, request.Path));
        Assert.Equal("Bearer aigateway-fixture", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey(Ai.Item1));
    }

    private static ByteArrayContent Bytes(string type) => new([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string type)
    {
        Assert.Equal("GET", request.Method);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Ai.Item1));
        return new(HttpStatusCode.OK) { Content = Bytes(type) };
    }
}
