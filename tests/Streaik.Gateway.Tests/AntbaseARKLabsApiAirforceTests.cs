using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AntbaseARKLabsApiAirforceTests
{
    private static readonly (string, string) Ant = ("X-Antbase-Key", "ant-fixture");
    private static readonly (string, string) Ark = ("X-ARKLabs-Key", "ark-fixture");
    private static readonly (string, string) Air = ("X-ApiAirforce-Key", "air-fixture");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string ArkMessages = "/api/anthropic/v1/messages";

    [Theory]
    [InlineData("antbase", Chat, Chat, false)]
    [InlineData("antbase", Messages, Messages, true)]
    [InlineData("antbase", Responses, Chat, false)]
    [InlineData("antbase", Vercel, Chat, true)]
    [InlineData("arklabs", Chat, Chat, true)]
    [InlineData("arklabs", Messages, Messages, false)]
    [InlineData("arklabs", Messages, Messages, true)]
    [InlineData("arklabs", Responses, Chat, true)]
    [InlineData("arklabs", Vercel, Chat, true)]
    [InlineData("apiairforce", Chat, Chat, false)]
    [InlineData("apiairforce", Messages, Messages, false)]
    [InlineData("apiairforce", Responses, Responses, true)]
    [InlineData("apiairforce", Vercel, Chat, true)]
    public async Task Text_uses_the_expected_upstream_dialect_and_preserves_native_options(string provider, string ingress, string upstream, bool stream)
    {
        var (hostName, prefix, credential) = provider switch
        {
            "antbase" => ("antbase.ai", "", Ant), "arklabs" => ("api.ark-labs.cloud", "/api", Ark), _ => ("api.airforce", "", Air)
        };
        var arkMessages = provider == "arklabs" && upstream == Messages;
        await using var host = await Start(request => FixtureHost.Reply(request with
        {
            Path = request.Path == ArkMessages ? Messages : prefix.Length != 0 && request.Path.StartsWith(prefix, StringComparison.Ordinal)
                ? request.Path[prefix.Length..] : request.Path
        }));
        var turn = ingress switch
        {
            Responses => "\"input\":\"Hi\"",
            Vercel => "\"messages\":[{\"id\":\"user\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"Hi\"}]}]",
            Messages => "\"max_tokens\":128,\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]",
            _ => "\"messages\":[{\"role\":\"user\",\"content\":\"Hi\"}]"
        };
        const string native = """{"nested":{"values":[true,null,0]},"model":"other","stream":false,"authorization":"forged"}""";
        var options = ingress == Vercel ? "\"providerMetadata\":{\"" + provider + "\":" + native + "}" : "\"" + provider + "\":" + native;
        (string, string)[] headers = arkMessages ? [credential] : [credential, ("anthropic-version", "2023-06-02"), ("anthropic-beta", "fixture-beta")];
        using var response = await host.PostAsync(ingress,
            "{\"model\":\"" + provider + "/vendor/Model\",\"stream\":" + (stream ? "true" : "false") + "," + turn + "," + options + "}",
            headers);
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains(upstream == Messages ? "future_content" : "future_response", result);
        if (stream && upstream == Messages) Assert.Contains("event: message_stop", result);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(hostName, sent.Host);
        Assert.Equal(arkMessages ? ArkMessages : prefix + upstream, sent.Path);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("[true,null,0]", sent.Body["nested"]!["values"]!.ToJsonString());
        Assert.False(sent.Body.AsObject().ContainsKey("authorization"));
        Assert.Equal("Bearer " + credential.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(credential.Item1));
        if (arkMessages)
        {
            Assert.False(sent.Headers.ContainsKey("x-api-key"));
            Assert.False(sent.Headers.ContainsKey("anthropic-version"));
        }
        else if (upstream == Messages)
        {
            Assert.Equal("2023-06-02", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
    }

    [Fact]
    public async Task Catalogs_keep_model_identity_and_modalities_and_airforce_needs_no_upstream_catalog_key()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.ark-labs.cloud" => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","max_tokens":8000},{"id":"gpt-image-1","owned_by":"vendor"},{"id":"openai/whisper-large-v3-turbo"}]}"""),
            "api.airforce" when request.Path == "/v1/models" => FixtureHost.Json("""{"data":[{"id":"veo-3"},{"id":"flux-dev"},{"id":"scribe_v1"}]}"""),
            _ => FixtureHost.Reply(request)
        });
        using var publicModels = await host.GetAsync("/v1/models");
        var anonymous = (await Body(publicModels))["data"]!.AsArray();
        Assert.Empty(anonymous);
        Assert.Empty(host.Requests);
        using var modelsResponse = await host.GetAsync("/v1/models", Ant, Ark, Air);
        var models = (await Body(modelsResponse))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("fixture", (string?)models["antbase/vendor/Model"]!["owned_by"]);
        Assert.Equal(8000, (int?)models["arklabs/vendor/Chat"]!["max_tokens"]);
        Assert.Equal("image", (string?)models["arklabs/gpt-image-1"]!["type"]);
        Assert.Equal("speech", (string?)models["arklabs/tts-1-hd"]!["type"]);
        Assert.Equal("transcription", (string?)models["arklabs/openai/whisper-large-v3-turbo"]!["type"]);
        Assert.Equal("video", (string?)models["apiairforce/veo-3"]!["type"]);
        Assert.False(Assert.Single(host.Requests, request => request is { Host: "api.airforce", Path: "/v1/models" }).Headers.ContainsKey("Authorization"));
        using var keyed = await host.PostAsync(Chat, """{"model":"apiairforce/chat","messages":[{"role":"user","content":"Hi"}]}""", Air);
        await GatewayTests.Success(keyed);
        using var unkeyed = await host.PostAsync(Chat, """{"model":"apiairforce/chat","messages":[{"role":"user","content":"Hi"}]}""", Ant, Ark);
        await GatewayTests.Success(unkeyed);
        var sends = host.Requests.Where(request => request.Path == Chat).ToArray();
        Assert.Equal("Bearer air-fixture", sends[0].Headers["Authorization"]);
        Assert.False(sends[1].Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("arklabs", "/api/v1/embeddings")]
    [InlineData("apiairforce", "/v1/embeddings")]
    public async Task Embeddings_keep_scoped_options_and_response_metadata(string provider, string path)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(path, request.Path);
            Assert.Equal("vendor/embed", (string?)request.Body!["model"]);
            Assert.Equal("[false,null]", request.Body["hint"]!.ToJsonString());
            return FixtureHost.Json("""{"data":[{"object":"embedding","index":0,"embedding":[0.2]}],"usage":{"prompt_tokens":3,"total_tokens":3},"trace":{"values":[null,0]}}""");
        });
        using var response = await host.PostAsync("/api/embeddings",
            $$$$"""{"model":"{{{{provider}}}}/vendor/embed","values":["test"],"providerOptions":{"{{{{provider}}}}":{"hint":[false,null],"model":"other"}}}""",
            provider == "arklabs" ? Ark : Air);
        var body = await Body(response);
        Assert.Equal("[null,0]", body["response"]!["body"]!["trace"]!["values"]!.ToJsonString());
    }

    [Fact]
    public async Task Images_use_batch_upstream_for_streaming_and_encode_airforce_reference_images()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("[false,null]", request.Body!["trace"]!.ToJsonString());
            Assert.Null(request.Body["stream"]);
            Assert.Equal("b64_json", (string?)request.Body["response_format"]);
            if (request.Host == "api.airforce")
            {
                Assert.Equal("/v1/images/generations", request.Path);
                Assert.Equal("AQID", (string?)request.Body["input_images"]![0]!["b64_json"]);
            }
            else Assert.Equal("/api/v1/images/generations", request.Path);
            return FixtureHost.Json("""{"data":[{"b64_json":"AQID","trace":{"steps":[null,5]}}],"diagnostics":{"ok":true}}""");
        });
        using var ark = await host.PostAsync("/v1/images/generations",
            """{"model":"arklabs/gpt-image-1","prompt":"draw","stream":true,"arklabs":{"trace":[false,null],"model":"other"}}""", Ark);
        var wire = await GatewayTests.Success(ark);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("diagnostics", wire);
        using var edit = await host.PostAsync("/v1/images/edits",
            """{"model":"apiairforce/flux-dev","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"apiairforce":{"trace":[false,null],"input_images":["forged"]}}""", Air);
        var result = await Body(edit);
        Assert.Equal("[null,5]", result["providerMetadata"]!["apiairforce"]!["data"]![0]!["trace"]!["steps"]!.ToJsonString());
        using var unsupported = await host.PostAsync("/v1/images/edits",
            """{"model":"arklabs/gpt-image-1","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}""", Ark);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Audio_preserves_native_sse_and_provider_transcription_shapes()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.ark-labs.cloud", "/api/v1/audio/speech") => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","trace":[null,0]}""",
                """{"type":"speech.audio.done","usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3}}"""),
            ("api.ark-labs.cloud", "/api/v1/audio/transcriptions") => FixtureHost.Json("""{"text":"hello","trace":[null,1]}"""),
            ("api.airforce", "/v1/audio/speech") => Binary("audio/pcm"),
            ("api.airforce", "/v1/audio/transcriptions") => FixtureHost.Json("""
                {"text":"hello world","language_code":"en","audio_duration_secs":2,"words":[{"type":"word","text":"hello","start":0,"end":0.6},
                 {"type":"spacing","text":" ","start":0.6,"end":0.7}],"trace":{"values":[null,7]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech",
            """{"model":"arklabs/gpt-4o-mini-tts","input":"speak","voice":"alloy","stream_format":"sse"}""", Ark);
        Assert.Contains("\"trace\":[null,0]", await GatewayTests.Success(speech));
        using var arkt = await host.PostAsync("/api/transcriptions",
            """{"model":"arklabs/openai/whisper-large-v3-turbo","audio":"AQID","mediaType":"audio/wav"}""", Ark);
        Assert.Equal("[null,1]", (await Body(arkt))["providerMetadata"]!["arklabs"]!["trace"]!.ToJsonString());
        using var airs = await host.PostAsync("/v1/audio/speech",
            """{"model":"apiairforce/eleven_v3","input":"speak","voice":"voice","response_format":"wav","stream_format":"sse","apiairforce":{"voice_settings":{"style":0.4}}}""", Air);
        Assert.Contains("AQID", await GatewayTests.Success(airs));
        var speechRequest = host.Requests.Single(request => request.Host == "api.airforce" && request.Path.EndsWith("/speech", StringComparison.Ordinal));
        Assert.Equal("pcm_24000", (string?)speechRequest.Body!["response_format"]);
        Assert.Equal(0.4, (double?)speechRequest.Body["voice_settings"]!["style"]);
        using var airt = await host.PostAsync("/api/transcriptions",
            """{"model":"apiairforce/scribe_v1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"apiairforce":{"language":"en","nested":{"v":[false,null]}}}}""", Air);
        var transcript = await Body(airt);
        Assert.Equal("hello", (string?)Assert.Single(transcript["segments"]!.AsArray())!["text"]);
        Assert.Equal("[null,7]", transcript["providerMetadata"]!["apiairforce"]!["trace"]!["values"]!.ToJsonString());
        Assert.Contains("language_code", host.Requests.Last().RawBody);
        Assert.Contains("{\"v\":[false,null]}", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task ArkLabs_preserves_subtitle_text_and_segment_timing()
    {
        const string srt = "1\r\n00:00:00,250 --> 00:00:01,000\r\nHello.\r\n\r\n";
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/audio/transcriptions", request.Path);
            Assert.Contains("srt", request.RawBody);
            return new(HttpStatusCode.OK) { Content = new StringContent(srt, System.Text.Encoding.UTF8, "application/x-subrip") };
        });
        using var response = await host.PostAsync("/api/transcriptions",
            """{"model":"arklabs/openai/whisper-large-v3-turbo","audio":"AQID","mediaType":"audio/wav","providerOptions":{"arklabs":{"response_format":"srt"}}}""", Ark);
        var result = await Body(response);
        Assert.Equal("Hello.", (string?)result["text"]);
        Assert.Equal(0.25, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Equal(srt, (string?)result["providerMetadata"]!["arklabs"]!["subtitles"]);
    }

    [Fact]
    public async Task Airforce_vercel_video_uses_catalog_modality_for_an_opaque_model_id()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/custom","type":"video"}]}"""),
            "/v1/video/generations" when (string?)request.Body!["model"] == "vendor/custom" => FixtureHost.Json("""{"task_id":"test"}"""),
            "/v1/video/tasks/test" => FixtureHost.Json("""{"status":"completed","result_url":"https://assets.example/video","trace":[null,3]}"""),
            "/video" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string turn = """{"model":"apiairforce/vendor/custom","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"animate"}]}]}""";
        using var unkeyed = await host.PostAsync(Vercel, turn);
        Assert.False(unkeyed.IsSuccessStatusCode);
        Assert.Equal("/v1/models", Assert.Single(host.Requests).Path);
        using var response = await host.PostAsync(Vercel, turn, Air);
        var output = await GatewayTests.Success(response);
        Assert.Contains("tool-output-available", output);
        Assert.Contains("[null,3]", output);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests.Where(request => request.Path is "/v1/models" or "/video"),
            request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("expired")]
    public async Task Video_polls_the_native_task_and_downloads_assets_without_credentials(string terminal)
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey(Air.Item1));
                return Binary("video/webm");
            }
            Assert.Equal("Bearer air-fixture", request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("/v1/video/generations", request.Path);
                Assert.Equal("reference", (string?)request.Body!["mode"]);
                Assert.Equal("veo-3", (string?)request.Body["model"]);
                Assert.Equal(5, (int?)request.Body["duration_seconds"]);
                Assert.Equal("AQID", (string?)request.Body["input_images"]![0]!["b64_json"]);
                Assert.Equal("[null,false]", request.Body["trace"]!.ToJsonString());
                return FixtureHost.Json("""{"task_id":"job+1","trace":{"created":true}}""");
            }
            Assert.Equal("/v1/video/tasks/job%2B1", request.Path);
            return FixtureHost.Json(++polls == 1 ? """{"status":"running","trace":[0]}"""
                : terminal == "completed" ? """{"status":"completed","result_url":"https://assets.example/video","trace":[1]}"""
                : """{"status":"expired","error":{"message":"job expired"},"trace":[2]}""");
        });
        using var started = await host.PostAsync("/api/videos", """
            {"model":"apiairforce/veo-3","prompt":"animate","duration":5,"inputReferences":[{"type":"file","data":"AQID","mediaType":"image/png"}],
             "providerOptions":{"apiairforce":{"model":"forged","mode":"forged","trace":[null,false]}}}
            """, Air);
        var job = await Body(started);
        Assert.True((bool?)job["providerMetadata"]!["apiairforce"]!["trace"]!["created"]);
        var statusRoute = "/api/videos/" + (string?)job["operation"];
        using var otherCaller = await host.GetAsync(statusRoute, (Air.Item1, "other-key"));
        Assert.Equal(HttpStatusCode.NotFound, otherCaller.StatusCode);
        using var pending = await host.GetAsync(statusRoute, Air);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var finished = await host.GetAsync(statusRoute, Air);
        var result = await Body(finished);
        if (terminal == "completed")
        {
            Assert.Equal("completed", (string?)result["status"]);
            Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
            Assert.Equal("[1]", result["providerMetadata"]!["apiairforce"]!["trace"]!.ToJsonString());
        }
        else Assert.Equal("job expired", (string?)result["error"]);
        Assert.Equal(terminal == "completed" ? 4 : 3, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddStreaikReferences(), antbaseARKLabsApiAirforce: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string type)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } } };
}
