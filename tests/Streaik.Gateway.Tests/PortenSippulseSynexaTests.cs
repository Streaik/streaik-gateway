using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Porten;
using Streaik.Providers.SippulseAI;
using Streaik.Providers.Synexa;

namespace Streaik.Gateway.Tests;

public sealed class PortenSippulseSynexaTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Opaque = """{"nested":[false,0,null,9007199254740993,{"flags":[true]}]}""";
    private static readonly (string, string) Porten = ("X-Porten-Key", "porten-fixture-secret");
    private static readonly (string, string) Sippulse = ("X-SippulseAI-Key", "sippulse-fixture-secret");
    private static readonly (string, string) Synexa = ("X-Synexa-Key", "synexa-fixture-secret");

    [Fact]
    public async Task Discovery_is_keyed_and_preserves_live_features_and_static_modalities()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("porten.ai", "/v1/models"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Porten.Item2, request.Headers["Authorization"]);
            return FixtureHost.Json("""
                {"data":[{"id":"vendor/cold","active":false,"features":["chat","vision"],"context_length":65536},
                {"id":"vendor/canvas","features":["image_generation"]},{"id":"vendor/vec","features":["embeddings"]}]}
                """);
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var absent = await GatewayTests.Success(anonymous);
        Assert.DoesNotContain("porten/", absent);
        Assert.DoesNotContain("synexa/", absent);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Porten, Sippulse, Synexa);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(65536, (int?)models["porten/vendor/cold"]!["context_window"]);
        Assert.Equal("language", (string?)models["porten/vendor/cold"]!["type"]);
        Assert.Equal("image", (string?)models["porten/vendor/canvas"]!["type"]);
        Assert.Equal("embedding", (string?)models["porten/vendor/vec"]!["type"]);
        Assert.Equal("image", (string?)models["synexa/google/nano-banana-pro"]!["type"]);
        Assert.Equal("video", (string?)models["synexa/google/veo3.1"]!["type"]);
        Assert.Equal("language", (string?)models["synexa/yorickvp/llava-13b"]!["type"]);
        Assert.DoesNotContain(models.Keys, id => id.StartsWith("sippulseai/", StringComparison.Ordinal));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Porten_routes_chat_to_the_native_endpoint(string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/models"
            ? FixtureHost.Json("""{"data":[{"id":"Vendor/Chat","features":["chat"]}]}""") : FixtureHost.Reply(request));
        var input = GatewayTests.Request(route, "porten/Vendor/Chat", stream);
        var options = JsonNode.Parse("""{"region":"eu","routing":OPAQUE,"model":"other","stream":false,"api_key":"wrong"}""".Replace("OPAQUE", Opaque));
        if (route == Chat) input["providerMetadata"] = new JsonObject { ["porten"] = options, ["synexa"] = new JsonObject { ["private"] = true } };
        else if (route == Responses) input["providerOptions"] = new JsonObject { ["porten"] = options };
        else AddOptions(input, route, "porten", options!.ToJsonString());
        using var response = await host.PostAsync(route, input.ToJsonString(), Porten, Synexa);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var upstream = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(("porten.ai", Chat), (upstream.Host, upstream.Path));
        Assert.Equal("Bearer " + Porten.Item2, upstream.Headers["Authorization"]);
        Assert.False(upstream.Headers.ContainsKey(Synexa.Item1));
        Assert.Equal("Vendor/Chat", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("eu", (string?)upstream.Body["region"]);
        Assert.Equal(Opaque, upstream.Body["routing"]!.ToJsonString());
        Assert.Null(upstream.Body["api_key"]);
        Assert.Null(upstream.Body["providerMetadata"]);
        Assert.Null(upstream.Body["providerOptions"]);
    }

    [Fact]
    public async Task Porten_forwards_native_embedding_and_image_fields_and_frames_image_batches()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""{"model":"vec","data":[{"index":0,"embedding":[0.5,1]}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{"kept":true}}"""),
            "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"},{"b64_json":"BAUG"}],"diagnostics":{"kept":true,"api_key":"porten-fixture-secret"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embed = await host.PostAsync("/api/embeddings", $$$$"""{"model":"porten/vec","values":["hi"],"providerOptions":{"porten":{"routing":{{{{Opaque}}}}}}}""", Porten);
        Assert.Contains("diagnostics", await GatewayTests.Success(embed));
        using var image = await host.PostAsync("/v1/images/generations", $$$"""{"model":"porten/flux","prompt":"draw","stream":true,"porten":{"routing":{{{Opaque}}}}}""", Porten);
        var wire = await GatewayTests.Success(image);
        Assert.Contains("AQID", wire);
        Assert.Contains("BAUG", wire);
        Assert.Contains("diagnostics", wire);
        Assert.DoesNotContain(Porten.Item2, wire);
        foreach (var request in host.Requests) Assert.Equal(Opaque, request.Body!["routing"]!.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)sent.Body!["response_format"]);
        Assert.Null(sent.Body["stream"]);
        using var edit = await host.PostAsync("/v1/images/edits", """{"model":"porten/flux","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}""", Porten);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    public async Task Sippulse_runs_with_raw_create_and_run_options(string route)
    {
        await using var host = await Start(request => request.Path == "/threads"
            ? FixtureHost.Json("""{"id":"thread 1","unexpected":{"keep":true}}""")
            : FixtureHost.Json("""{"choices":[{"message":{"content":"agent-answer"}}],"usage":{"prompt_tokens":3,"completion_tokens":2},"unknown":true,"secret":"sippulse-fixture-secret"}"""));
        var input = GatewayTests.Request(route, "sippulseai/agent_1", false);
        AddOptions(input, route, "sippulseai", $$$"""{"additional_instructions":"native","opaque":{{{Opaque}}},"run":{"content":"wrong","role":"wrong","vendor":{{{Opaque}}}}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Sippulse, Porten);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent-answer", wire);
        Assert.Contains("unexpected", wire);
        Assert.Contains("thread 1", wire);
        Assert.DoesNotContain(Sippulse.Item2, wire);
        Assert.Collection(host.Requests, create =>
        {
            AssertSippulse(create, "/threads");
            Assert.Equal("agent_1", (string?)create.Body!["agent_id"]);
            Assert.Equal("native", (string?)create.Body["additional_instructions"]);
            Assert.Equal(Opaque, create.Body["opaque"]!.ToJsonString());
            Assert.Null(create.Body["run"]);
        }, run =>
        {
            AssertSippulse(run, "/threads/thread%201/run");
            Assert.Equal("hello", (string?)run.Body!["content"]);
            Assert.Equal("user", (string?)run.Body["role"]);
            Assert.Equal(Opaque, run.Body["vendor"]!.ToJsonString());
        });
    }

    [Theory]
    [InlineData(Web)]
    [InlineData(Responses)]
    public async Task Sippulse_vercel_stream_exposes_events_and_replays_its_receipt_without_creating_another_thread(string continuationRoute)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/threads" => FixtureHost.Json("""{"id":"thread_1"}"""),
            "/threads/thread_1/stream" when (string?)request.Body!["content"] == "new turn" =>
                FixtureHost.Sse("""{"event":"message_complete","content":"continued"}"""),
            "/threads/thread_1/stream" => FixtureHost.Sse("""{"event":"message_chunk","content":"first"}""",
                """{"event":"future_event","native":[false,null],"api_key":"sippulse-fixture-secret"}""",
                """{"event":"message_complete","content":"first turn"}""",
                """{"event":"message_report","usage":{"prompt_tokens":4,"completion_tokens":2}}"""),
            "/threads/thread_1/run" when (string?)request.Body!["content"] == "new turn" =>
                FixtureHost.Json("""{"choices":[{"message":{"content":"continued"}}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync(Web, GatewayTests.Request(Web, "sippulseai/agent_1", true).ToJsonString(), Sippulse);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("data-sippulseai-event", wire);
        Assert.Contains("future_event", wire);
        Assert.Contains(" turn", wire);
        Assert.DoesNotContain(Sippulse.Item2, wire);
        var receipt = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).Single(part => (string?)part["type"] == "tool-output-available");
        var id = (string)receipt["toolCallId"]!;
        var continuation = continuationRoute == Responses ? $$$"""
            {"model":"sippulseai/agent_1","input":[{"role":"user","content":"old turn"},
             {"type":"mcp_call","id":"{{{id}}}","server_label":"sippulseai","name":"sippulseai_session","arguments":"{}","output":{"agent_id":"agent_1","thread_id":"thread_1"}},
             {"role":"user","content":"new turn"}]}
            """ : $$$"""
            {"model":"sippulseai/agent_1","messages":[
              {"id":"m1","role":"user","parts":[{"type":"text","text":"old turn"}]},
              {"id":"m2","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"sippulseai_session","toolCallId":"{{{id}}}",
               "state":"output-available","providerExecuted":true,"input":{},"output":{{{receipt["output"]!.ToJsonString()}}},
               "callProviderMetadata":{{{receipt["providerMetadata"]!.ToJsonString()}}}}]},
              {"id":"m3","role":"user","parts":[{"type":"text","text":"new turn"}]}]}
            """;
        using var second = await host.PostAsync(continuationRoute, continuation, Sippulse);
        Assert.Contains("continued", await GatewayTests.Success(second));
        Assert.Single(host.Requests, request => request.Path == "/threads");
    }

    [Theory]
    [InlineData("abort")]
    [InlineData("message_chunk")]
    public async Task Sippulse_incomplete_stream_is_failed_not_completed(string evt)
    {
        await using var host = await Start(_ => FixtureHost.Sse($$"""{"event":"{{evt}}","reason":"sippulse-fixture-secret","content":"partial"}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"sippulseai/agent_1","input":"test","stream":true,"sippulseai":{"thread_id":"thread_1"}}
            """, Sippulse);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.failed", wire);
        Assert.DoesNotContain("response.completed", wire);
        Assert.DoesNotContain(Sippulse.Item2, wire);
        AssertSippulse(Assert.Single(host.Requests), "/threads/thread_1/stream");
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Web, true)]
    public async Task Synexa_text_bridges_the_prediction_without_normalizing_native_json(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            AssertSynexa(request, "/v1/predictions");
            Assert.Equal("yorickvp/llava-13b", (string?)request.Body!["model"]);
            Assert.Contains("hello", (string)request.Body["input"]!["prompt"]!);
            Assert.Equal(Opaque, request.Body["input"]!["future"]!.ToJsonString());
            Assert.Null(request.Body["input"]!["model"]);
            Assert.Null(request.Body["input"]!["wait"]);
            return FixtureHost.Json("""{"id":"text-1","status":"succeeded","output":{"text":"prediction-text"},"metrics":{"input_tokens":4,"output_tokens":2},"native_echo":[1,null]}""");
        });
        var input = GatewayTests.Request(route, "synexa/yorickvp/llava-13b", stream);
        AddOptions(input, route, "synexa", $$$"""{"future":{{{Opaque}}},"model":"other","wait":{"type":"poll"}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Synexa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("prediction-text", wire);
        Assert.Contains("native_echo", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Synexa_image_edit_uses_blocking_wait_and_downloads_inline_media_without_provider_auth()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/predictions" => FixtureHost.Json("""{"id":"img 1","status":"starting"}"""),
            "/v1/predictions/img%201/wait" => FixtureHost.Json("""{"id":"img 1","status":"succeeded","output":{"url":"https://assets.example.com/image?signature=private-signed-value"},"diagnostics":{"unknown":[null,true]}}"""),
            "/image?signature=private-signed-value" => Binary("image/webp"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/images", $$$$$"""
            {"model":"synexa/google/nano-banana-pro","prompt":"edit it","size":"512x512","seed":42,
              "files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
              "mask":{"type":"file","mediaType":"image/png","data":"BAUG"},"providerOptions":{"synexa":{"image":"wrong","future":{{{{{Opaque}}}}},"wait":{"timeoutSeconds":25}}}}
            """, Synexa, Porten);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:image/webp;base64,AQID", wire);
        Assert.Contains("diagnostics", wire);
        Assert.DoesNotContain("private-signed-value", wire);
        Assert.Collection(host.Requests, create =>
        {
            AssertSynexa(create, "/v1/predictions");
            var input = create.Body!["input"]!;
            Assert.Equal("data:image/png;base64,AQID", (string?)input["image"]);
            Assert.Equal("data:image/png;base64,BAUG", (string?)input["mask"]);
            Assert.Equal(42, (int?)input["seed"]);
            Assert.Equal(Opaque, input["future"]!.ToJsonString());
        }, wait =>
        {
            AssertSynexa(wait, "/v1/predictions/img%201/wait");
            Assert.Equal(25, (int?)wait.Body!["timeout"]);
        }, asset =>
        {
            Assert.Equal("assets.example.com", asset.Host);
            Assert.False(asset.Headers.ContainsKey("authorization"));
            Assert.False(asset.Headers.ContainsKey("x-api-key"));
            Assert.False(asset.Headers.ContainsKey(Porten.Item1));
        });
    }

    [Fact]
    public async Task Synexa_speech_sse_and_transcription_preserve_prediction_metadata_and_request_options()
    {
        await using var host = await Start(request => (string?)request.Body?["model"] switch
        {
            "vendor/tts" => FixtureHost.Json("""{"status":"succeeded","output":"data:audio/wav;base64,AQID","speech_output":[false,null]}"""),
            "vendor/whisper" => FixtureHost.Json("""{"status":"succeeded","output":{"text":"hello there","language":"nl","segments":[{"start":0.25,"end":0.75,"text":"hello"}]},"transcription_output":[false,null]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"synexa/vendor/tts","input":"hello","voice":"custom","response_format":"wav","stream_format":"sse","synexa":{"future":{{{Opaque}}}}}
            """, Synexa);
        var sse = await GatewayTests.Success(speech);
        Assert.Contains("speech.audio.done", sse);
        Assert.Contains("AQID", sse);
        using var stt = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"synexa/vendor/whisper","audio":"AQID","mediaType":"audio/wav","providerOptions":{"synexa":{"future":{{{{Opaque}}}},"translate":false}}}
            """, Synexa);
        var transcript = await Body(stt);
        Assert.Equal("hello there", (string?)transcript["text"]);
        Assert.Equal(0.25, (double?)transcript["segments"]![0]!["startSecond"]);
        Assert.Equal("[false,null]", transcript["providerMetadata"]!["synexa"]!["prediction"]!["transcription_output"]!.ToJsonString());
        Assert.Collection(host.Requests, tts =>
        {
            AssertSynexa(tts, "/v1/predictions");
            Assert.Equal("custom", (string?)tts.Body!["input"]!["voice"]);
            Assert.Equal("wav", (string?)tts.Body["input"]!["format"]);
            Assert.Equal(Opaque, tts.Body["input"]!["future"]!.ToJsonString());
        }, sttRequest =>
        {
            AssertSynexa(sttRequest, "/v1/predictions");
            Assert.Equal("data:audio/wav;base64,AQID", (string?)sttRequest.Body!["input"]!["audio"]);
            Assert.False((bool)sttRequest.Body["input"]!["translate"]!);
            Assert.Equal(Opaque, sttRequest.Body["input"]!["future"]!.ToJsonString());
        });
    }

    [Fact]
    public async Task Synexa_polls_after_a_nonterminal_blocking_reply_and_never_resubmits_a_prediction()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/predictions" or "/v1/predictions/p1/wait" => FixtureHost.Json("""{"id":"p1","status":"processing"}"""),
            "/v1/predictions/p1" => FixtureHost.Json("""{"id":"p1","status":"succeeded","output":"done"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"synexa/vendor/text","input":"hi","synexa":{"wait":{"intervalMs":100}}}
            """, Synexa);
        Assert.Contains("done", await GatewayTests.Success(response));
        Assert.Equal(["POST", "POST", "GET"], host.Requests.Select(request => request.Method));
    }

    [Fact]
    public async Task Synexa_treats_a_failed_blocking_reply_as_terminal_and_redacts_provider_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/predictions" => FixtureHost.Json("""{"id":"p1","status":"processing"}"""),
            "/v1/predictions/p1/wait" => FixtureHost.Json("""{"id":"p1","status":"failed","error":"Model unavailable synexa-fixture-secret"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """{"model":"synexa/vendor/text","input":"hi"}""", Synexa);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(Synexa.Item2, await response.Content.ReadAsStringAsync());
        Assert.Equal(["/v1/predictions", "/v1/predictions/p1/wait"], host.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task Synexa_video_keeps_operations_stateless_across_pending_and_completed_polls()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/predictions" => FixtureHost.Json("""{"id":"vid-1","status":"starting","native":[0,null]}"""),
            "/v1/predictions/vid-1" when ++polls == 1 => FixtureHost.Json("""{"id":"vid-1","status":"processing"}"""),
            "/v1/predictions/vid-1" => FixtureHost.Json("""{"id":"vid-1","status":"succeeded","output":"data:video/mp4;base64,AQID"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/videos", $$$$$"""
            {"model":"synexa/google/veo3.1","prompt":"animate","duration":5,"generateAudio":false,
              "providerOptions":{"synexa":{"future":{{{{{Opaque}}}}},"wait":{"type":"block"}}}}
            """, Synexa);
        var started = await Body(response);
        var operation = (string)started["operation"]!;
        Assert.StartsWith("synexa/", operation, StringComparison.Ordinal);
        using var pending = await host.GetAsync("/api/videos/" + operation, Synexa);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var done = await host.GetAsync("/api/videos/" + operation, Synexa);
        var finished = await Body(done);
        Assert.Equal("completed", (string?)finished["status"]);
        Assert.Equal("AQID", (string?)finished["videos"]![0]!["data"]);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        AssertSynexa(create, "/v1/predictions");
        Assert.Equal("google/veo3.1", (string?)create.Body!["model"]);
        Assert.Equal(Opaque, create.Body["input"]!["future"]!.ToJsonString());
        Assert.False((bool)create.Body["input"]!["generate_audio"]!);
        Assert.Null(create.Body["input"]!["wait"]);
        Assert.Equal(3, host.Requests.Count);
    }

    private static void AddOptions(JsonObject input, string route, string provider, string options)
    {
        if (route == Web) input["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else input[provider] = JsonNode.Parse(options);
    }

    private static void AssertSippulse(FixtureHost.UpstreamRequest request, string path)
    {
        Assert.Equal(("api.sippulse.ai", path), (request.Host, request.Path));
        Assert.Equal(Sippulse.Item2, request.Headers["api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Porten.Item1));
    }

    private static void AssertSynexa(FixtureHost.UpstreamRequest request, string path)
    {
        Assert.Equal(("api.synexa.ai", path), (request.Host, request.Path));
        Assert.Equal(Synexa.Item2, request.Headers["x-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Porten.Item1));
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3])
        { Headers = { ContentType = new(mime) } } };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddPorten().AddSippulseAI().AddSynexa().AddStreaikReferences(),
            additionalHttpClients: ["porten", "porten-assets", "sippulseai", "synexa", "synexa-assets"]);
}
