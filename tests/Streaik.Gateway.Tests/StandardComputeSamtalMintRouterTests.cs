using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class StandardComputeSamtalMintRouterTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Standard = "standardcompute", Samtal = "samtal", Mint = "mintrouter";
    private const string StandardHost = "api.stdcmpt.com", SamtalHost = "api.samtal.moln.ai", MintHost = "api.mintrouter.ai";
    private const string Unknown = """{"MixedCase":[null,false,9007199254740993]}""";
    private const string Options = $$"""{"native_extra":{{Unknown}},"model":"forged","input":"forged","messages":[],"stream":false,"authorization":"forged"}""";

    [Fact]
    public async Task Catalog_preserves_model_and_voice_types_and_uses_only_the_selected_credentials()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.GetAsync("/v1/models", Key(Standard), Key(Samtal), Key(Mint));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("Compute model", (string?)models[Standard + "/vendor/Model"]!["name"]);
        Assert.Equal(96000, (int?)models[Standard + "/vendor/Model"]!["context_window"]);
        Assert.Equal("language", (string?)models[Samtal + "/llm"]!["type"]);
        Assert.Equal("speech", (string?)models[Samtal + "/spectra-v1/voice_1"]!["type"]);
        Assert.DoesNotContain(Samtal + "/other-audio", models.Keys);
        Assert.Equal("language", (string?)models[Mint + "/vendor/Model"]!["type"]);
        Assert.Equal("image", (string?)models[Mint + "/vendor/flux-pro"]!["type"]);
        Assert.Equal("video", (string?)models[Mint + "/vendor/sora-2"]!["type"]);
        Assert.False(host.Requests.Single(request => request.Host == StandardHost).Headers.ContainsKey("Authorization"));
        Assert.All(host.Requests.Where(request => request.Host == SamtalHost), request => CheckAuth(request, Samtal));
        CheckAuth(host.Requests.Single(request => request.Host == MintHost), Mint);
    }

    [Theory]
    [InlineData(Standard, Responses, Responses, false)]
    [InlineData(Standard, Responses, Responses, true)]
    [InlineData(Standard, Chat, Chat, false)]
    [InlineData(Standard, Chat, Chat, true)]
    [InlineData(Standard, Messages, Messages, false)]
    [InlineData(Standard, Messages, Messages, true)]
    [InlineData(Standard, Vercel, Responses, true)]
    [InlineData(Samtal, Chat, Chat, false)]
    [InlineData(Samtal, Chat, Chat, true)]
    [InlineData(Samtal, Responses, Chat, false)]
    [InlineData(Samtal, Messages, Chat, true)]
    [InlineData(Samtal, Vercel, Chat, true)]
    [InlineData(Mint, Chat, Chat, true)]
    [InlineData(Mint, Responses, Responses, false)]
    [InlineData(Mint, Messages, Messages, false)]
    [InlineData(Mint, Messages, Messages, true)]
    [InlineData(Mint, Vercel, Responses, true)]
    public async Task Text_prefers_native_protocols_and_preserves_scoped_json(string provider, string path, string upstreamPath, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var model = provider == Samtal ? "llm" : "vendor/Model";
        var input = Turn(path, provider + "/" + model, stream);
        if (path == Vercel) input["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(Options), ["openai"] = new JsonObject { ["leak"] = true } };
        else input[provider] = JsonNode.Parse(Options);
        using var response = await host.PostAsync(path, input.ToJsonString(), Key(provider), ("X-OpenAI-Key", "other-secret"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (path == upstreamPath) Assert.Contains(path == Messages && stream ? "future_content" : "future_response", wire);
        if (stream && path == Chat) Assert.EndsWith("data: [DONE]", wire.TrimEnd());
        if (stream && path == Messages && upstreamPath == Messages) Assert.Contains("event: message_stop", wire);
        if (path == Vercel) Assert.Contains("text-delta", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstreamPath, sent.Path);
        Assert.Equal(provider switch { Standard => StandardHost, Samtal => SamtalHost, _ => MintHost }, sent.Host);
        CheckAuth(sent, provider);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), sent.Body["native_extra"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["leak"]);
        if (upstreamPath == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.False(sent.Headers.ContainsKey("x-api-key"));
        }
    }

    [Theory]
    [InlineData(Standard)]
    [InlineData(Samtal)]
    [InlineData(Mint)]
    public async Task Inference_does_not_use_another_providers_key(string provider)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream request expected."));
        using var response = await host.PostAsync(Chat, Turn(Chat, provider + "/llm", false).ToJsonString(), ("X-OpenAI-Key", "other-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Samtal_speech_keeps_voice_and_options_on_buffered_streaming_and_chat_routes()
    {
        await using var host = await Start(request =>
        {
            Assert.StartsWith("/v1/text-to-speech/voice_1", request.Path);
            var reply = Binary("application/octet-stream");
            reply.Headers.Add("X-Request-Id", "speech-fixture");
            reply.Headers.Add("Set-Cookie", "do-not-return=secret");
            return reply;
        });
        using var sdk = await host.PostAsync("/api/speech", $$"""
            {"model":"samtal/spectra-v1/voice_1","text":"read it","voice":"wrong","language":"sv","speed":1.2,
             "providerOptions":{"samtal":{"output_format":"pcm_24000","voice_settings":{{Unknown}},"include_word_timestamps":false,"text":"wrong","model_id":"wrong"} } }
            """, Key(Samtal));
        var output = await Body(sdk);
        Assert.Equal("AQID", (string?)output["audio"]!["base64"]);
        Assert.Equal("audio/pcm", (string?)output["audio"]!["mediaType"]);
        var first = Assert.Single(host.Requests);
        Assert.Equal("/v1/text-to-speech/voice_1?output_format=pcm_24000&include_word_timestamps=false", first.Path);
        Assert.Equal("read it", (string?)first.Body!["text"]);
        Assert.Equal("spectra-v1", (string?)first.Body["model_id"]);
        Assert.Equal("sv", (string?)first.Body["language_code"]);
        Assert.Equal(1.2, (double?)first.Body["speed"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), first.Body["voice_settings"]));
        Assert.Equal("voice_1", (string?)output["providerMetadata"]![Samtal]!["voice_id"]);
        Assert.DoesNotContain("do-not-return", output.ToJsonString());

        using var native = await host.PostAsync("/v1/audio/speech", """
            {"model":"samtal/spectra-v1","input":"read it","voice":"voice_1","stream_format":"sse"}
            """, Key(Samtal));
        var frames = await GatewayTests.Success(native);
        Assert.Contains("AQID", frames);
        Assert.Contains("speech.audio.done", frames);
        Assert.Equal("/v1/text-to-speech/voice_1/stream?output_format=mp3_44100_128", host.Requests.Last().Path);

        using var chat = await host.PostAsync(Vercel, """
            {"model":"samtal/spectra-v1","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"read it"}]}],
             "providerMetadata":{"samtal":{"voice_id":"voice_1","output_format":"wav"}}}
            """, Key(Samtal));
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Equal("/v1/text-to-speech/voice_1/stream?output_format=wav", host.Requests.Last().Path);
        Assert.All(host.Requests, request => CheckAuth(request, Samtal));
    }

    [Fact]
    public async Task MintRouter_images_keep_native_metadata_inline_outputs_and_complete_buffered_edits()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" or "/v1/images/edits" => FixtureHost.Json($$"""
                {"created":1,"data":[{"url":"https://cdn.example/pic.png"}],"diagnostics":{{Unknown}}}
                """),
            "/pic.png" => Binary("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var generate = await host.PostAsync("/api/images", $$"""
            {"model":"mintrouter/vendor/flux-pro","prompt":"illustration","providerOptions":{"mintrouter":{"native_extra":{{Unknown}},"model":"forged"} } }
            """, Key(Mint));
        var result = await Body(generate);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), result["providerMetadata"]![Mint]!["diagnostics"]));
        var outbound = host.Requests.First();
        Assert.Equal("vendor/flux-pro", (string?)outbound.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), outbound.Body["native_extra"]));

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"mintrouter/vendor/flux-pro","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true}
            """, Key(Mint));
        var stream = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("diagnostics", stream);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits");
        Assert.False(sent.Stream);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body!["images"]![0]!["image_url"]);
        Assert.All(host.Requests.Where(request => request.Host == "cdn.example"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task MintRouter_video_uses_native_job_state_and_downloads_without_forwarding_credentials()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos" => FixtureHost.Json($$"""{"request_id":"video_1","status":"queued","queue":{{Unknown}}}"""),
            "/v1/videos/video_1" => ++polls == 1 ? FixtureHost.Json("""{"status":"running","progress":5}""") : FixtureHost.Json($$"""
                {"status":"succeeded","model":"vendor/sora-2","video_url":"https://cdn.example/clip.mp4","diagnostics":{{Unknown}}}
                """),
            "/clip.mp4" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var create = await host.PostAsync("/api/videos", $$"""
            {"model":"mintrouter/vendor/sora-2","prompt":"clouds","duration":4,
             "providerOptions":{"mintrouter":{"native_extra":{{Unknown}},"model":"forged","prompt":"forged","seconds":"8","authorization":"forged"} } }
            """, Key(Mint));
        var job = await Body(create);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), job["providerMetadata"]![Mint]!["queue"]));
        var start = Assert.Single(host.Requests);
        Assert.Equal("vendor/sora-2", (string?)start.Body!["model"]);
        Assert.Equal("clouds", (string?)start.Body["prompt"]);
        Assert.Equal("4", (string?)start.Body["seconds"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), start.Body["native_extra"]));
        Assert.Null(start.Body["authorization"]);
        var url = $"/api/videos/{(string?)job["operation"]}";
        using var pending = await host.GetAsync(url, Key(Mint));
        Assert.Equal(5, (int?)(await Body(pending))["providerMetadata"]![Mint]!["progress"]);
        using var completed = await host.GetAsync(url, Key(Mint));
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), result["providerMetadata"]![Mint]!["diagnostics"]));
        Assert.All(host.Requests.Where(request => request.Host == MintHost), request => CheckAuth(request, Mint));
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    private static JsonObject Turn(string path, string model, bool stream) => (JsonObject)JsonNode.Parse(path switch
    {
        Responses => $$"""{"model":"{{model}}","input":"hi","stream":{{stream.ToString().ToLowerInvariant()}}}""",
        Messages => $$"""{"model":"{{model}}","max_tokens":32,"messages":[{"role":"user","content":"hi"}],"stream":{{stream.ToString().ToLowerInvariant()}}}""",
        Vercel => $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
        _ => $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}],"stream":{{stream.ToString().ToLowerInvariant()}}}"""
    })!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            (StandardHost, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","display_name":"Compute model","context_length":96000}]}"""),
            (SamtalHost, "/v1/models") => FixtureHost.Json("""[{"model_id":"spectra-v1","can_do_text_to_speech":true},{"model_id":"other-audio","can_do_text_to_speech":false}]"""),
            (SamtalHost, "/v1/voices") => FixtureHost.Json("""{"voices":[{"voice_id":"voice_1","name":"Reader"}]}"""),
            (MintHost, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model"},{"id":"vendor/flux-pro"},{"id":"vendor/sora-2"}]}"""),
            _ => reply(request)
        }, configure: services => services.AddStandardCompute().AddSamtal().AddMintRouter().AddStreaikReferences(),
            additionalHttpClients: [Standard, Samtal, Mint, "mintrouter-assets"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", provider + "-fixture");
    private static void CheckAuth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal("Bearer " + Key(provider).Item2, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("X-OpenAI-Key"));
    }

    private static HttpResponseMessage Binary(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
