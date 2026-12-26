using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AurikoBeastLabEdenTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Native = """{"items":[1,null,{"future":true}]}""";
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    [Fact]
    public async Task Catalog_lists_native_modalities_smart_routing_and_beast_prices_with_scoped_credentials()
    {
        await using var host = await Start();
        using var unauthed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("edenai/", await GatewayTests.Success(unauthed));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("auriko"), Key("beastlabai"), Key("edenai"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(m => (string)m!["id"]!);
        Assert.Equal("language", (string?)models["auriko/vendor/text"]!["type"]);
        Assert.Equal("language", (string?)models["beastlabai/beast-nano"]!["type"]);
        Assert.NotNull(models["beastlabai/beast-nano"]!["pricing"]);
        Assert.Equal("language", (string?)models["edenai/@edenai"]!["type"]);
        Assert.Equal(32000, (int?)models["edenai/vendor/text"]!["context_window"]);
        Assert.Equal("image", (string?)models["edenai/vendor/draw"]!["type"]);
        Assert.Equal("speech", (string?)models["edenai/vendor/voice"]!["type"]);
        Assert.Equal("transcription", (string?)models["edenai/vendor/listen"]!["type"]);
        Assert.Equal(6, host.Requests.Count);
        Assert.All(host.Requests, sent => Assert.Equal("Bearer " + Key(sent.Host switch
        {
            "api.auriko.ai" => "auriko", "api.beastlab.ai" => "beastlabai", _ => "edenai"
        }).Item2, sent.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("auriko", Chat, false)]
    [InlineData("beastlabai", Chat, false)]
    [InlineData("beastlabai", Responses, false)]
    [InlineData("beastlabai", Messages, true)]
    [InlineData("beastlabai", Web, true)]
    public async Task Compatible_chat_uses_existing_bridges_and_keeps_reported_cost(string provider, string route, bool stream)
    {
        await using var host = await Start();
        var request = TextRequest(provider, route, stream);
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), Key("edenai"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_native", wire);
        Assert.Contains(provider == "auriko" ? "0.041" : "0.062", wire);
        Assert.Contains("gateway", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        CheckTextRequest(sent, provider, stream);
    }

    [Theory]
    [InlineData(Messages, Messages)]
    [InlineData(Responses, Responses)]
    [InlineData(Web, Responses)]
    public async Task Auriko_streams_native_messages_and_responses(string route, string upstream)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(route, TextRequest("auriko", route, true).ToJsonString(), Key("auriko"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_native", wire);
        Assert.Contains("0.041", wire);
        if (route == Web)
            Assert.Equal("hello", (string?)GatewayTests.Part(wire, "text-delta")["delta"]);
        else
            Assert.Contains(upstream == Messages ? "event: message_stop" : "event: response.completed", wire);

        var sent = Assert.Single(host.Requests);
        Assert.Equal(("POST", "api.auriko.ai", upstream), (sent.Method, sent.Host, sent.Path));
        CheckTextRequest(sent, "auriko", true);
        if (upstream == Messages)
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Auriko_native_stream_keeps_billed_usage_and_the_separate_routing_summary()
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Chat, TextRequest("auriko", Chat, true).ToJsonString(), Key("auriko"));
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Equal(3, frames.Length);
        Assert.Equal(0.041m, (decimal?)frames[1]["metadata"]!["gateway"]!["cost"]);
        Assert.Equal(3, (int?)frames[1]["usage"]!["prompt_tokens"]);
        Assert.Equal("0.041", (string?)frames[1]["usage"]!["estimated_cost"]);
        Assert.Equal("best", (string?)frames[2]["usage"]!["chosen_route"]);
        Assert.Null(frames[2]["metadata"]?["gateway"]?["cost"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        CheckTextRequest(sent, "auriko", true);
    }

    [Theory]
    [InlineData(Chat, "/v3/chat/completions", false)]
    [InlineData(Chat, "/v3/chat/completions", true)]
    [InlineData(Responses, "/v3/responses", false)]
    [InlineData(Responses, "/v3/responses", true)]
    [InlineData(Messages, "/v3/v1/messages", false)]
    [InlineData(Messages, "/v3/v1/messages", true)]
    [InlineData(Web, "/v3/responses", true)]
    public async Task Eden_uses_native_protocols_and_keeps_native_extensions(string route, string upstream, bool stream)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(route, TextRequest("edenai", route, stream).ToJsonString(), Key("edenai"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route is Responses or Web)
        {
            Assert.Contains("0.093", wire);
            Assert.Contains("provider-trace", wire);
            Assert.Contains("future_native", wire);
        }
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        CheckTextRequest(sent, "edenai", stream);
        if (route == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        }
    }

    [Fact]
    public async Task Eden_images_preserve_native_options_and_metadata_for_generation_and_edits()
    {
        await using var host = await Start();
        using var generation = await host.PostAsync("/api/images", """
            {"model":"edenai/vendor/draw","prompt":"clouds","seed":91,"aspectRatio":"16:9",
             "providerOptions":{"edenai":{"style":{"use":["watercolor",null]},"model":"wrong","stream":true}}}
            """, Key("edenai"));
        var result = await Body(generation);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(0.23m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.True((bool?)result["providerMetadata"]!["edenai"]!["data"]![0]!["future_native"]);
        var sent = Assert.Single(host.Requests, item => item.Method == "POST");
        Assert.Equal("vendor/draw", (string?)sent.Body!["model"]);
        Assert.Equal(91, (int?)sent.Body["seed"]);
        Assert.Equal("16:9", (string?)sent.Body["aspect_ratio"]);
        Assert.Equal("watercolor", (string?)sent.Body["style"]!["use"]![0]);
        Assert.Null(sent.Body["stream"]);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"edenai/vendor/draw","prompt":"remove","images":[{"file_id":"file_1"}],
             "mask":{"image_url":"data:image/png;base64,AQID"},"stream":true,"edenai":{"native_edit":true}}
            """, Key("edenai"));
        var frame = Assert.Single(Frames(await GatewayTests.Success(edit)));
        Assert.Equal("image_edit.completed", (string?)frame["type"]);
        Assert.Equal("AQID", (string?)frame["b64_json"]);
        Assert.True((bool?)frame["providerMetadata"]!["edenai"]!["data"]![0]!["future_native"]);
        var edits = Assert.Single(host.Requests, item => item.Path == "/v3/images/edits");
        Assert.Equal("file_1", (string?)edits.Body!["images"]![0]!["file_id"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)edits.Body["mask"]!["image_url"]);
        Assert.True((bool?)edits.Body["native_edit"]);
    }

    [Fact]
    public async Task Eden_downloads_returned_public_assets_without_provider_credentials()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/v3/images/generations" => FixtureHost.Json("""{"data":[{"url":"https://assets.example.org/output.png?private=1","future_native":true}]}"""),
            "/output.png?private=1" => Binary("image/png"),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"edenai/vendor/draw","prompt":"clouds"}""", Key("edenai"));
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.DoesNotContain("private=1", body.ToJsonString());
        var delivery = Assert.Single(host.Requests, item => item.Host == "assets.example.org");
        Assert.False(delivery.Headers.ContainsKey("Authorization"));
        Assert.False(delivery.Headers.ContainsKey("X-edenai-Key"));
    }

    [Fact]
    public async Task Eden_speech_passes_native_options_and_completes_after_buffered_audio()
    {
        await using var host = await Start();
        using var response = await host.PostAsync("/api/speech", """
            {"model":"edenai/vendor/voice","text":"hello","voice":"one","outputFormat":"wav","speed":1.1,
             "providerOptions":{"edenai":{"tuning":{"values":[1,null]},"voice":"wrong"}}}
            """, Key("edenai"));
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.Equal("lab", (string?)body["providerMetadata"]!["edenai"]!["provider"]);
        Assert.Equal(0.17m, (decimal?)body["providerMetadata"]!["gateway"]!["cost"]);
        var call = Assert.Single(host.Requests);
        Assert.Equal("one", (string?)call.Body!["voice"]);
        Assert.Equal("wav", (string?)call.Body["response_format"]);
        Assert.Equal(1, (int?)call.Body["tuning"]!["values"]![0]);

        using var stream = await host.PostAsync("/v1/audio/speech", """
            {"model":"edenai/vendor/voice","input":"hello","voice":"one","stream_format":"sse"}
            """, Key("edenai"));
        var frames = Frames(await GatewayTests.Success(stream));
        Assert.Equal("AQID", (string?)frames[0]["audio"]);
        Assert.Equal("speech.audio.done", (string?)frames[1]["type"]);
        Assert.All(host.Requests, item => Assert.Null(item.Body!["stream_format"]));
    }

    [Fact]
    public async Task Eden_transcription_preserves_timed_segments_and_raw_diagnostics_and_emits_native_completion()
    {
        await using var host = await Start();
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"edenai/vendor/listen","audio":"AQID","mediaType":"audio/wav","language":"nl",
             "providerOptions":{"edenai":{"prompt":"use these names","extra":{"custom":true}}}}
            """, Key("edenai"));
        var transcript = await Body(sdk);
        Assert.Equal("hello", (string?)transcript["text"]);
        Assert.Equal(1.25, (double?)transcript["segments"]![0]!["endSecond"]);
        Assert.Equal("speaker-1", (string?)transcript["providerMetadata"]!["edenai"]!["segments"]![0]!["speaker"]);
        Assert.Equal(0.12m, (decimal?)transcript["providerMetadata"]!["gateway"]!["cost"]);
        var sent = Assert.Single(host.Requests);
        Assert.Contains("vendor/listen", sent.RawBody);
        Assert.Contains("use these names", sent.RawBody);
        Assert.Contains("custom", sent.RawBody);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "source.wav");
        form.Add(new StringContent("edenai/vendor/listen"), "model");
        form.Add(new StringContent("true"), "stream");
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("edenai"));
        var frames = Frames(await GatewayTests.Success(streamed));
        Assert.Equal("hello", (string?)frames[0]["delta"]);
        Assert.Equal("hello", (string?)frames[1]["text"]);
        Assert.All(host.Requests, item => Assert.DoesNotContain("name=stream", item.RawBody));
    }

    private static JsonObject TextRequest(string provider, string route, bool stream)
    {
        var request = GatewayTests.Request(route, $"{provider}/vendor/text", stream);
        var options = JsonNode.Parse($$"""{"future_option":{{Native}},"authorization":"invalid","model":"not-the-model","stream":false}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        return request;
    }

    private static void CheckTextRequest(FixtureHost.UpstreamRequest sent, string provider, bool stream)
    {
        Assert.Equal("vendor/text", (string?)sent.Body!["model"]);
        Assert.Equal(Native, sent.Body["future_option"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal($"Bearer {Key(provider).Item2}", sent.Headers["Authorization"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply ?? Reply, aurikoBeastLabEden: true);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest sent) => sent.Path switch
    {
        "/v1/models" when sent.Host == "api.beastlab.ai" => FixtureHost.Json("""{"data":[{"id":"beast-nano"}]}"""),
        "/v1/models" or "/v3/models" => FixtureHost.Json("""{"data":[{"id":"vendor/text","model_name":"Text","context_length":32000,"pricing":{"input_cost_per_token":"0.000001","output_cost_per_token":0.000002}}]}"""),
        "/v3/images/models" => FixtureHost.Json("""{"data":[{"id":"vendor/draw"}]}"""),
        "/v3/audio/speech/models" => FixtureHost.Json("""{"data":[{"id":"vendor/voice"}]}"""),
        "/v3/audio/transcriptions/models" => FixtureHost.Json("""{"data":[{"id":"vendor/listen"}]}"""),
        Chat when sent.Stream => FixtureHost.Sse(First,
            sent.Host == "api.auriko.ai" ? AurikoFinish : BeastFinish,
            sent.Host == "api.auriko.ai" ? AurikoSummary : BeastUsage, "[DONE]"),
        Chat => FixtureHost.Json(ChatBody.Replace("$usage", sent.Host == "api.auriko.ai" ? "\"estimated_cost\":\"0.041\"" : "\"cost\":0.062")),
        Messages when sent.Host == "api.auriko.ai" && sent.Stream => FixtureHost.Sse(FixtureHost.MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello","future_native":true}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2,"estimated_cost":"0.041"}}""",
            FixtureHost.MessageStop),
        Responses when sent.Host == "api.auriko.ai" && sent.Stream => FixtureHost.Sse(ResponseTextDelta,
            $$"""{"type":"response.completed","sequence_number":2,"response":{{AurikoResponse}}}"""),
        "/v3/chat/completions" => FixtureHost.Reply(sent with { Path = Chat }),
        "/v3/responses" when sent.Stream => FixtureHost.Sse(ResponseTextDelta,
            $$"""{"type":"response.completed","sequence_number":2,"cost":"0.093","response":{{EdenResponse}}}"""),
        "/v3/responses" => FixtureHost.Json(EdenResponse),
        "/v3/v1/messages" => FixtureHost.Reply(sent with { Path = Messages }),
        "/v3/images/edits" or "/v3/images/generations" => FixtureHost.Json("""{"data":[{"b64_json":"AQID","future_native":true}],"cost":0.23}"""),
        "/v3/audio/speech" => Audio(),
        "/v3/audio/transcriptions" => FixtureHost.Json("""{"text":"hello","language":"nl","duration":1.25,"segments":[{"text":"hello","start":0,"end":1.25,"speaker":"speaker-1"}],"cost":0.12}"""),
        _ => throw new InvalidOperationException(sent.Path)
    };

    private static HttpResponseMessage Audio()
    {
        var response = Binary("audio/wav");
        response.Headers.Add("x-edenai-provider", "lab");
        response.Headers.Add("x-edenai-cost", "0.17");
        return response;
    }

    private static HttpResponseMessage Binary(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static JsonNode[] Frames(string sse) => sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();

    private const string ChatBody = """
        {"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/text","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"metadata":{"future_native":{"chosen":true}},"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5,$usage}}
        """;
    private const string First = """
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/text","choices":[{"index":0,"delta":{"content":"hello"}}],"metadata":{"future_native":{"chosen":true}},"cost":"0.062"}
        """;
    private const string AurikoFinish = """
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5,"estimated_cost":"0.041"}}
        """;
    private const string AurikoSummary = """
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/text","choices":[],"usage":{"prompt_tokens":0,"completion_tokens":0,"total_tokens":0,"chosen_route":"best"}}
        """;
    private const string BeastFinish = """
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"future_native":{"decision":true}}
        """;
    private const string BeastUsage = """
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/text","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}
        """;
    private const string ResponseTextDelta = """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"hello"}""";
    private const string AurikoResponse = """
        {"id":"resp_1","object":"response","model":"vendor/text","status":"completed","created_at":1,"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5},"output":[{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"hello","annotations":[]}]}],"cost":0.041,"future_native":{"chosen":true}}
        """;
    private const string EdenResponse = """
        {"id":"resp_1","object":"response","model":"vendor/text","status":"completed","created_at":1,"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5},"output":[{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"hello","annotations":[]}]}],"cost":0.093,"metadata":{"trace":"provider-trace"},"future_native":{"chosen":true}}
        """;
}
