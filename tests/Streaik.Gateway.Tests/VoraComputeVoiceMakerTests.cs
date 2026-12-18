using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class VoraComputeVoiceMakerTests
{
    private const string Vora = "voracompute", Maker = "voicemaker", VoraModel = Vora + "/qwen4-35b-a3b";
    private const string Chat = "/v1/chat/completions", ApiChat = "/api/chat";

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData(Chat, Chat, true)]
    [InlineData("/v1/responses", "/v1/responses", false)]
    [InlineData("/v1/responses", "/v1/responses", true)]
    [InlineData("/v1/messages", "/v1/messages", false)]
    [InlineData("/v1/messages", "/v1/messages", true)]
    [InlineData(ApiChat, Chat, true)]
    public async Task Vora_routes_to_native_protocol_and_forwards_options(string ingress, string expected, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var input = GatewayTests.Request(ingress, VoraModel, stream);
        var options = new JsonObject { ["future_option"] = new JsonArray(4, false), ["model"] = "ignored" };
        if (ingress == ApiChat) input["providerMetadata"] = new JsonObject { [Vora] = options };
        else input[Vora] = options;
        using var result = await host.PostAsync(ingress, input.ToJsonString(), Key(Vora));
        Assert.Contains("hello", await GatewayTests.Success(result));
        var request = Assert.Single(host.Requests);
        Assert.Equal(expected, request.Path);
        Assert.Equal("api.voracompute.com", request.Host);
        Assert.Equal("Bearer fixture-voracompute", request.Headers["Authorization"]);
        Assert.Equal(stream, request.Stream);
        Assert.Equal("qwen4-35b-a3b", (string?)request.Body!["model"]);
        Assert.Equal("[4,false]", request.Body["future_option"]!.ToJsonString());
        if (ingress == ApiChat) Assert.True((bool?)request.Body["stream_options"]!["include_usage"]);
        if (ingress == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Vora_api_chat_preserves_reasoning_for_stateless_replay_and_reports_final_usage()
    {
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"id":"chat_1","model":"qwen4-35b-a3b","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"previous thought"}}]}""",
            """{"id":"chat_1","model":"qwen4-35b-a3b","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"chat_1","model":"qwen4-35b-a3b","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":5,"total_tokens":17}}""", "[DONE]"));
        var input = GatewayTests.Request(ApiChat, VoraModel, true);
        using var first = await host.PostAsync(ApiChat, input.ToJsonString(), Key(Vora));
        var events = (await GatewayTests.Success(first)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var end = Assert.Single(events, part => (string?)part["type"] == "reasoning-end");
        var finish = Assert.Single(events, part => (string?)part["type"] == "finish");
        Assert.Equal(17, (int?)finish["messageMetadata"]?["usage"]?["totalTokens"]);
        var assistant = JsonNode.Parse("""{"id":"a","role":"assistant","parts":[{"type":"reasoning","text":"previous thought"},{"type":"text","text":"hello"}]}""")!;
        assistant["parts"]![0]!["providerMetadata"] = end["providerMetadata"]!.DeepClone();
        input["messages"]!.AsArray().Add(assistant);
        input["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var second = await host.PostAsync(ApiChat, input.ToJsonString(), Key(Vora));
        await GatewayTests.Success(second);
        var previous = Assert.Single(host.Requests.Last().Body!["messages"]!.AsArray(), message => (string?)message?["role"] == "assistant");
        Assert.Equal("previous thought", (string?)previous!["reasoning_content"]);
    }

    [Fact]
    public async Task Catalog_and_action_slugs_route_with_native_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"qwen4-35b-a3b","type":"chat","max_output_tokens":32768,"context_window":1000000}]}"""),
            "/dev/v1/explain" => FixtureHost.Json("""{"requestId":"vm-task","result":"Sannu","tokens_used":12}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var models = await host.GetAsync("/v1/models", Key(Maker), Key(Vora));
        var rows = (await Body(models))["data"]!.AsArray();
        void Model(string id, string type, string? tag = null)
        {
            var row = Assert.Single(rows, row => (string?)row!["id"] == id);
            Assert.Equal(type, (string?)row!["type"]);
            if (tag is not null) Assert.Contains(row["tags"]!.AsArray(), item => (string?)item == tag);
        }
        Model(VoraModel, "language");
        Model(Maker + "/tts", "speech", "realtime");
        Model(Maker + "/transcribe", "transcription", "realtime");
        Model(Maker + "/animate", "video", "video");
        foreach (var action in new[] { "explain", "summarize", "simplify", "translate" }) Model(Maker + "/" + action, "language", action == "translate" ? "translate" : null);
        using var translation = await host.PostAsync(ApiChat, """
            {"model":"voicemaker/translate","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"voicemaker":{"language":"en","target_language":"ha","max_words":20,"action":"simplify"}}}
            """, Key(Maker));
        var text = await GatewayTests.Success(translation);
        Assert.Contains("Sannu", text);
        Assert.Contains("vm-task", text);
        var task = host.Requests.Last().Body!;
        Assert.Equal("translate", (string?)task["action"]);
        Assert.Equal("ha", (string?)task["target_language"]);
        Assert.Null(task["model"]);
    }

    [Fact]
    public async Task Batch_jobs_poll_and_assets_do_not_receive_authentication()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/dev/v1/transcribe" => FixtureHost.Json("""{"job_id":"trans_fixture","status":"queued"}"""),
            "/dev/v1/transcribe/trans_fixture" => FixtureHost.Json("""{"status":"completed","text":"Sannu","detected_language":"ha","segments":[{"start":0,"end":1,"text":"Sannu","speaker":"SPEAKER_00"}]}"""),
            "/dev/v1/tts/generate" => FixtureHost.Json("""{"id":"vit_fixture","status":"queued"}"""),
            "/dev/v1/tts/vit_fixture" => FixtureHost.Json("""{"status":"completed","output_format":"wav","audio_url":"https://audio.example.net/result.wav?sig=private"}"""),
            "/dev/v1/animate/generate" => FixtureHost.Json("""{"job_id":"anim_fixture","status":"queued"}"""),
            "/dev/v1/animate/anim_fixture" => FixtureHost.Json("""{"status":"completed","video_url":"https://video.example.net/result.mp4?sig=private"}"""),
            "/result.wav?sig=private" => Asset("audio/wav"),
            "/result.mp4?sig=private" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"voicemaker/transcribe","audio":"https://user.example.net/clip.wav",
             "providerOptions":{"voicemaker":{"diarization":true,"num_speakers":2}}}
            """, Key(Maker));
        var transcription = await GatewayTests.Success(transcript);
        Assert.Contains("SPEAKER_00", transcription);
        Assert.Equal("https://user.example.net/clip.wav", (string?)host.Requests.First().Body!["audio"]);

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"voicemaker/tts","text":"Sannu","language":"ha","providerOptions":{"voicemaker":{"mode":"async","voice_id":"okoro"}}}
            """, Key(Maker));
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        var speechRequest = Assert.Single(host.Requests, request => request.Path == "/dev/v1/tts/generate");
        Assert.Equal("okoro", (string?)speechRequest.Body!["voice_id"]);
        Assert.Equal("async", (string?)speechRequest.Body["mode"]);

        using var start = await host.PostAsync("/api/videos", """
            {"model":"voicemaker/animate","providerOptions":{"voicemaker":{"image_url":"https://user.example.net/portrait.jpg","audio_url":"https://user.example.net/clip.wav"}}}
            """, Key(Maker));
        var operation = (string)(await Body(start))["operation"]!;
        Assert.StartsWith("voicemaker/", operation);
        Assert.DoesNotContain("anim_fixture", operation);
        using var status = await host.GetAsync($"/api/videos/{operation}", Key(Maker));
        Assert.Equal("completed", (string?)(await Body(status))["status"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "user.example.net");
        Assert.All(host.Requests.Where(request => request.Host is "audio.example.net" or "video.example.net"), request =>
            Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData("tts", "tts")]
    [InlineData("transcribe", "asr")]
    public async Task Realtime_token_is_model_scoped_and_not_cached(string model, string kind)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/dev/v1/auth/stream-token", request.Path);
            Assert.Equal(kind, (string?)request.Body!["type"]);
            Assert.Equal(45, (int?)request.Body["expires_in"]);
            Assert.Equal("Bearer fixture-voicemaker", request.Headers["Authorization"]);
            return FixtureHost.Json($$"""{"token":"vmst_fixture","type":"{{kind}}","expires_at":"{{DateTimeOffset.UtcNow.AddSeconds(45):O}}"}""");
        });
        using var response = await host.PostAsync("/api/realtime/token/voicemaker/" + model,
            """{"sessionConfig":{"providerOptions":{"voicemaker":{"expires_in":45,"type":"spoofed"}}}}""", Key(Maker));
        var lease = await Body(response);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("vmst_fixture", (string?)lease["token"]);
        Assert.Equal($"wss://api.myvoicemaker.ai/dev/v1/{model}/stream", (string?)lease["url"]);
        Assert.DoesNotContain("fixture-voicemaker", lease.ToJsonString());
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", "fixture-" + id);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddVoraCompute().AddVoiceMaker(),
            additionalHttpClients: [Vora, Maker, Maker + "-assets"]);
    private static HttpResponseMessage Asset(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
