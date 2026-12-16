using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.WrenAI;
using Streaik.Providers.XVoice;
using Streaik.Providers.ZyloAPI;

namespace Streaik.Gateway.Tests;

public sealed class ZyloXVoiceWrenTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Images = "/v1/images/generations", Speech = "/v1/audio/speech", Transcription = "/v1/audio/transcriptions";
    private const string Future = "{\"nested\":[null,false,3]}";
    private const string ZyloModels = """{"data":[{"id":"vendor/model","owned_by":"vendor"},{"id":"vendor/paint","type":"image"}]}""";
    private const string XVoiceModels = """{"data":[{"id":"timber","type":"tts","speech_options":{"custom":true}},{"id":"take-note","type":"stt"}]}""";
    private const string WrenAsk = "/api/v2/stream/agent_ask";

    [Fact]
    public async Task Discovery_uses_provider_credentials_and_preserves_model_modalities()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" when r.Host == "api.zyloai.net" => FixtureHost.Json(ZyloModels),
            "/v1/models" when r.Host == "api.xvoice.dev" => FixtureHost.Json(XVoiceModels),
            "/v1/voices?model=timber" => FixtureHost.Json("""{"data":[{"id":"alto","name":"Alto","locale":"en-US"}]}"""),
            "/api/v2/projects?orgId=42" => FixtureHost.Json("""{"projects":[{"id":7,"displayName":"BI","type":"AGENTIC"},{"id":9,"type":"LEGACY"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key("zyloapi"), Key("xvoice"), Key("wrenai", "42:wren-token"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Equal("language", models["zyloapi/vendor/model"]);
        Assert.Equal("image", models["zyloapi/vendor/paint"]);
        Assert.Equal("speech", models["xvoice/timber/alto"]);
        Assert.Equal("transcription", models["xvoice/take-note"]);
        Assert.Equal("language", models["wrenai/projects/7"]);
        Assert.DoesNotContain("wrenai/projects/9", models.Keys);
        foreach (var request in host.Requests)
            Assert.Equal(request.Host switch { "api.xvoice.dev" => "Bearer xvoice-key", "api.zyloai.net" => "Bearer zyloapi-key", _ => "Bearer wren-token" },
                request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Zylo_chat_preserves_options_and_raw_response_extensions(string route, bool stream)
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json(ZyloModels) : r.Stream
            ? Event(null, """{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{"role":"assistant","content":"zylo reply"},"finish_reason":null}],"future_response":{"nested":[null,false,3]}}""",
                """{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/model","choices":[{"index":0,"message":{"role":"assistant","content":"zylo reply"},"finish_reason":"stop"}],"future_response":{"nested":[null,false,3]}}"""));
        var body = Turn(route, "zyloapi/vendor/model", stream);
        body[route == Web ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"zyloapi":{"future":{"nested":[null,false,3]},"model":"wrong"},"other":{"ignored":true}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("zyloapi"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("zylo reply", wire);
        Assert.Contains("future_response", wire);
        var upstream = Assert.Single(host.Requests, r => r.Path == Chat);
        Assert.Equal("Bearer zyloapi-key", upstream.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)upstream.Body!["model"]);
        Assert.Equal(Future, upstream.Body["future"]!.ToJsonString());
        Assert.Null(upstream.Body["providerOptions"]);
    }

    [Fact]
    public async Task Zylo_images_default_inline_without_forwarding_auth_to_assets()
    {
        await using var host = await Start(r => r.Host == "assets.example" ? Binary("image/png") : r.Path == "/v1/models" ? FixtureHost.Json(ZyloModels)
            : FixtureHost.Json($$"""{"created":1,"output_format":"png","data":[{"url":"https://assets.example/generated.png?temporary=1","future":{{Future}}},{"b64_json":"BAUG"}],"job":"image-job"}"""));
        const string image = """{"model":"zyloapi/vendor/paint","prompt":"draw","n":2,"providerOptions":{"zyloapi":{"future":{"nested":[null,false,3]}}}}""";
        using var batch = await host.PostAsync(Images, image, Key("zyloapi"));
        var json = JsonNode.Parse(await GatewayTests.Success(batch))!;
        Assert.Equal("AQID", (string?)json["data"]![0]!["b64_json"]);
        Assert.Null(json["data"]![0]!["url"]);
        Assert.Equal(Future, json["providerMetadata"]!["zyloapi"]!["data"]![0]!["future"]!.ToJsonString());

        using var stream = await host.PostAsync(Images, image.Insert(1, "\"stream\":true,"), Key("zyloapi"));
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("BAUG", wire);
        using var web = await host.PostAsync(Web, Turn(Web, "zyloapi/vendor/paint", true).ToJsonString(), Key("zyloapi"));
        Assert.Contains("data:image/png;base64,AQID", await GatewayTests.Success(web));
        Assert.All(host.Requests.Where(r => r.Host == "assets.example"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
        Assert.All(host.Requests.Where(r => r.Path == Images), r => Assert.Equal("b64_json", (string?)r.Body!["response_format"]));
        var assetsBeforeUrl = host.Requests.Count(r => r.Host == "assets.example");
        using var explicitUrl = await host.PostAsync(Images, image.Insert(1, "\"response_format\":\"url\","), Key("zyloapi"));
        var urlOutput = JsonNode.Parse(await GatewayTests.Success(explicitUrl))!;
        Assert.Equal("https://assets.example/generated.png?temporary=1", (string?)urlOutput["data"]![0]!["url"]);
        Assert.Equal(assetsBeforeUrl, host.Requests.Count(r => r.Host == "assets.example"));
        using var form = new MultipartFormDataContent { { new StringContent("zyloapi/vendor/paint"), "model" }, { new StringContent("draw"), "prompt" } };
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "input.png");
        using var edits = await host.PostFormAsync("/v1/images/edits", form, Key("zyloapi"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edits.StatusCode);
    }

    [Fact]
    public async Task XVoice_speech_supports_binary_native_sse_and_vercel_audio()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json(XVoiceModels) : (string?)r.Body!["stream_format"] == "sse"
            ? Event(null, """{"type":"speech.audio.delta","audio":"AQID","future":true}""", """{"type":"speech.audio.done","usage":{"input_tokens":2},"native":true}""")
            : Binary("audio/wav"));
        using var native = await host.PostAsync(Speech, """{"model":"xvoice/timber/alto","input":"hello","voice":"ignored","stream_format":"sse","xvoice":{"future":{"nested":[null,false,3]}}}""", Key("xvoice"));
        Assert.Contains("\"native\":true", await GatewayTests.Success(native));
        using var binary = await host.PostAsync(Speech, """{"model":"xvoice/timber/alto","input":"hello"}""", Key("xvoice"));
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var structured = await host.PostAsync("/api/speech/stream", """{"model":"xvoice/timber","voice":"alto","text":[{"type":"text","text":"hel"},{"type":"text","text":"lo"}],"includeRawChunks":true,"outputFormat":{"type":"wav","rate":24000}}""", Key("xvoice"));
        var stream = await GatewayTests.Success(structured);
        Assert.Contains("\"future\":true", stream);
        Assert.Contains("\"native\":true", stream);
        var chat = Turn(Web, "xvoice/timber", true);
        chat["providerMetadata"] = JsonNode.Parse("""{"xvoice":{"voice":"alto","stream_format":"sse","response_format":"wav"}}""");
        using var web = await host.PostAsync(Web, chat.ToJsonString(), Key("xvoice"));
        Assert.Contains("data:audio/wav;base64,AQID", await GatewayTests.Success(web));
        Assert.All(host.Requests.Where(r => r.Path == Speech), r =>
        {
            Assert.Equal("Bearer xvoice-key", r.Headers["Authorization"]);
            Assert.Equal("timber", (string?)r.Body!["model"]);
            Assert.Equal("alto", (string?)r.Body["voice"]);
            Assert.Equal("hello", (string?)r.Body["input"]);
        });
        Assert.Equal(Future, host.Requests.First().Body!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task XVoice_transcription_preserves_native_and_vercel_events()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json(XVoiceModels) :
            r.RawBody!.Contains("name=stream", StringComparison.Ordinal) ? Event(null,
                """{"type":"transcript.text.delta","delta":"hello","future":{"value":false}}""",
                """{"type":"transcript.text.done","text":"hello","usage":{"seconds":1.25},"native":true}""")
            : FixtureHost.Json("""{"text":"hello","usage":{"seconds":1.25},"native":true}"""));
        using var form = new MultipartFormDataContent { { new StringContent("xvoice/take-note"), "model" },
            { new StringContent("true"), "stream" }, { new StringContent("""{"xvoice":{"future":{"nested":[null,false,3]}}}"""), "providerOptions" } };
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "clip.wav");
        using var native = await host.PostFormAsync(Transcription, form, Key("xvoice"));
        Assert.Contains("\"native\":true", await GatewayTests.Success(native));
        Assert.Contains(Future, host.Requests.First().RawBody);

        using var batch = await host.PostAsync("/api/transcriptions", """{"model":"xvoice/take-note","audio":"AQID","mediaType":"audio/wav"}""", Key("xvoice"));
        var batchWire = await GatewayTests.Success(batch);
        Assert.Contains("1.25", batchWire);
        Assert.Contains("\"native\":true", batchWire);
        using var stream = await host.PostAsync("/api/transcriptions/stream", """{"model":"xvoice/take-note","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}""", Key("xvoice"));
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("transcript-final", wire);
        Assert.Contains("\"native\":true", wire);
        Assert.Contains("1.25", wire);
        using var realtime = await host.PostAsync("/api/realtime/token/xvoice/take-note", "{}", Key("xvoice"));
        Assert.False(realtime.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Wren_checkpoint_and_side_channels_replay_without_gateway_state()
    {
        await using var host = await Start(r => r.Path == WrenAsk ? Sse(
            Frame("init", """{"threadId":"thread-7","threadResponseId":"turn/7"}""") +
            Frame("thinking", """{"block_id":1,"content":"planning"}""") +
            Frame("user_question", $$"""{"questionId":"question-7","future":{{Future}}}"""))
            : FixtureHost.Json($$"""{"accepted":true,"future":{{Future}}}"""));
        using var first = await host.PostAsync(Responses, """{"model":"wrenai/projects/7","input":"hello","providerOptions":{"wrenai":{"idempotencyKey":"once","sessionProperties":{"source":"ui"},"request":{"question":"raw question","future":{"nested":[null,false,3]}}}}}""", Key("wrenai", "42:wren-token"));
        var checkpoint = JsonNode.Parse(await GatewayTests.Success(first))!;
        Assert.Equal("incomplete", (string?)checkpoint["status"]);
        var replay = checkpoint["providerMetadata"]!["wrenai"]!;
        Assert.Equal("turn/7", (string?)replay["threadResponseId"]);
        Assert.Equal(Future, replay["checkpoint"]!["data"]!["future"]!.ToJsonString());
        var ask = Assert.Single(host.Requests);
        Assert.Equal("Bearer wren-token", ask.Headers["Authorization"]);
        Assert.Equal("once", ask.Headers["Idempotency-Key"]);
        Assert.Equal("source=ui", ask.Headers["X-Wren-Session-Properties"]);
        Assert.Equal("raw question", (string?)ask.Body!["question"]);
        Assert.Equal(Future, ask.Body["future"]!.ToJsonString());

        foreach (var (operation, endpoint, method) in new[] { ("answer", "user_input", "POST"), ("cancel", "cancellation", "POST"),
            ("status", "status?projectId=7", "GET"), ("result", "result?projectId=7", "GET") })
        {
            var next = new JsonObject { ["model"] = "wrenai/projects/7", ["input"] = "continue",
                ["providerMetadata"] = new JsonObject { ["wrenai"] = replay.DeepClone() },
                ["providerOptions"] = new JsonObject { ["wrenai"] = new JsonObject { ["operation"] = operation, ["questionId"] = "question-7", ["freeText"] = "yes" } } };
            using var side = await host.PostAsync(Responses, next.ToJsonString(), Key("wrenai", "wren-token"));
            Assert.Contains("\"accepted\":true", await GatewayTests.Success(side));
            var outbound = host.Requests.Last();
            Assert.Equal($"{WrenAsk}/turn%2F7/{endpoint}", outbound.Path);
            Assert.Equal(method, outbound.Method);
            if (operation == "answer") Assert.Equal("yes", (string?)outbound.Body!["freeText"]);
        }
        using var messages = await host.PostAsync(Messages, Turn(Messages, "wrenai/projects/7", false).ToJsonString(), Key("wrenai"));
        Assert.Contains("pause_turn", await GatewayTests.Success(messages));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Web, true)]
    [InlineData(Responses, true)]
    public async Task Wren_agent_preserves_reasoning_provider_tools_and_raw_events(string route, bool stream)
    {
        await using var host = await Start(_ => Sse(Frame("init", """{"threadId":"t1","threadResponseId":22}""") +
            Frame("thinking", """{"content":"plan"}""") + Frame("thinking_done", "{}") +
            Frame("tool_call", """{"id":"tool_1","name":"query","input":{"statement":"test"}}""") +
            Frame("tool_result", """{"id":"tool_1","status":"ok","native_extra":true}""") +
            Frame("answer", """{"content":"wren reply"}""") + Frame("done", """{"usage":{"inputTokens":4,"outputTokens":3},"trace_id":"trace-1"}""")));
        using var request = await host.PostAsync(route, Turn(route, "wrenai/projects/7", stream).ToJsonString(), Key("wrenai"));
        var wire = await GatewayTests.Success(request);
        Assert.Contains("wren reply", wire);
        Assert.Contains("native_extra", wire);
        Assert.Contains("trace-1", wire);
        if (route == Web)
        {
            Assert.Contains(GatewayTests.ProviderProgress(wire, "wrenai"), part => part["event"]?.ToJsonString().Contains("trace-1", StringComparison.Ordinal) == true);
            Assert.Contains("tool-output-available", wire);
        }
        if (route == Responses) { Assert.Contains("response.reasoning_summary_text.delta", wire); Assert.Contains("mcp_call", wire); }
    }

    [Fact]
    public async Task Wren_deadline_cancels_the_upstream_event_read()
    {
        using var stalled = new StallAfterFrame(Frame("init", """{"threadId":"waiting"}"""));
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StreamContent(stalled)
            { Headers = { ContentType = new("text/event-stream") } } });
        using var response = await host.PostAsync(Responses,
            """{"model":"wrenai/projects/7","input":"hello","stream":true,"wrenai":{"timeoutSeconds":1}}""", Key("wrenai"));
        await stalled.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain("response.completed", await response.Content.ReadAsStringAsync());
    }

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"messages":[{"role":"user","content":"hello"}],"max_tokens":40}""",
            Web => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        body["model"] = model;
        if (route != Web && stream) body["stream"] = true;
        return body;
    }

    private static (string, string) Key(string id, string? value = null) => ($"X-{id}-Key", value ?? id + "-key");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddZyloAPI().AddXVoice().AddWrenAI(),
            additionalHttpClients: ["zyloapi", "zyloapi-assets", "xvoice", "wrenai"]);

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
    private static HttpResponseMessage Sse(string data) => new(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Event(string? name, params string[] data) => Sse(string.Concat(data.Select(item => Frame(name, item))));
    private static string Frame(string? name, string data) => (name is null ? "" : $"event: {name}\n") + $"data: {data}\n\n";

    private sealed class StallAfterFrame(string frame) : MemoryStream(Encoding.UTF8.GetBytes(frame))
    {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            try { await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
    }
}
