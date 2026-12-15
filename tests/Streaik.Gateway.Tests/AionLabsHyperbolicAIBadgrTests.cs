using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AionLabsHyperbolicAIBadgrTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Images = "/v1/images/generations";
    private const string Speech = "/v1/audio/speech";
    private const string Transcriptions = "/v1/audio/transcriptions";
    private const string HyperbolicHost = "api.hyperbolic.ai";
    private const string HyperbolicModelsPath = "/inference/v1/models";
    private const string HyperbolicChatPath = "/inference/v1/chat/completions";
    private const string AionModels = """
        {"models":[{"id":"vendor/Model","name":"Aion Model","date":"2026-01-01","context_length":32768,
         "max_completion_tokens":4096,"pricing":{"prompt":"0.000002","completion":0.000004,"input_cache_read":"0.0000005"}}]}
        """;
    private const string HyperbolicModels = """
        {"data":[{"id":"vendor/Model","owned_by":"fixture","context_length":8192,"input_price":2,"output_price":4}]}
        """;
    private const string Unknown = """{"futureKey":[1,null,{"MixedCase":true}]}""";
    private const string Transcript = """
        {"text":"hello","duration":2.5,"language":"en","segments":[{"text":"hello","start":0.25,"end":2.5,"native":[1,null]}],"future":{"x":[1,null]}}
        """;
    private static readonly (string, string) AionLabs = ("X-AionLabs-Key", "aion-fixture");
    private static readonly (string, string) Hyperbolic = ("X-Hyperbolic-Key", "hyperbolic-fixture");
    private static readonly (string, string) AIBadgr = ("X-AIBadgr-Key", "badgr-fixture");

    [Fact]
    public async Task Discovery_requires_provider_credentials_and_lists_native_and_media_models()
    {
        await using var host = await FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            ("api.aionlabs.ai", "/v1/models") => FixtureHost.Json(AionModels),
            (HyperbolicHost, HyperbolicModelsPath) => FixtureHost.Json(HyperbolicModels),
            ("aibadgr.com", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","owned_by":"fixture"},{"id":"stt"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }, aionLabsHyperbolicAIBadgr: true);
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var authenticated = await host.GetAsync("/v1/models", AionLabs, Hyperbolic, AIBadgr);
        var models = (await Body(authenticated))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        var aion = models["aionlabs/vendor/Model"]!;
        Assert.Equal("Aion Model", (string?)aion["name"]);
        Assert.Equal(32768, (int?)aion["context_window"]);
        Assert.Equal(4096, (int?)aion["max_tokens"]);
        Assert.Equal(0.0000005m, Price(aion["pricing"]!["input_cache_read"]));
        var hyperbolic = models["hyperbolic/vendor/Model"]!;
        Assert.Equal(8192, (int?)hyperbolic["context_window"]);
        Assert.Equal(0.000004m, Price(hyperbolic["pricing"]!["output"]));
        Assert.Equal("speech", (string?)models["aibadgr/tts"]!["type"]);
        Assert.Equal("transcription", (string?)models["aibadgr/stt"]!["type"]);
        Assert.Equal("image", (string?)models["aibadgr/image"]!["type"]);
        Assert.True(models.ContainsKey("aibadgr/vendor/Model"));
        Assert.False(Assert.Single(host.Requests, r => r.Host == "api.aionlabs.ai").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer hyperbolic-fixture", Assert.Single(host.Requests, r => r.Host == HyperbolicHost).Headers["Authorization"]);
        Assert.Equal("Bearer badgr-fixture", Assert.Single(host.Requests, r => r.Host == "aibadgr.com").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("aionlabs", "api.aionlabs.ai", Chat, Chat, false)]
    [InlineData("aionlabs", "api.aionlabs.ai", Responses, Responses, true)]
    [InlineData("aionlabs", "api.aionlabs.ai", Messages, Chat, false)]
    [InlineData("hyperbolic", HyperbolicHost, Chat, HyperbolicChatPath, true)]
    [InlineData("hyperbolic", HyperbolicHost, Responses, HyperbolicChatPath, false)]
    [InlineData("hyperbolic", HyperbolicHost, Messages, HyperbolicChatPath, true)]
    [InlineData("aibadgr", "aibadgr.com", Chat, Chat, false)]
    [InlineData("aibadgr", "aibadgr.com", Responses, Chat, true)]
    [InlineData("aibadgr", "aibadgr.com", Messages, Messages, false)]
    [InlineData("aibadgr", "aibadgr.com", Messages, Messages, true)]
    public async Task Text_routes_native_or_bridged_protocols_without_losing_unknown_fields(
        string provider, string upstreamHost, string route, string upstreamRoute, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path == "/v1/models" ? FixtureHost.Json(AionModels) : ReplyToText(r),
            aionLabsHyperbolicAIBadgr: true);
        var input = route switch
        {
            Responses => "\"input\":\"hello\"",
            Messages => """
                "max_tokens":12,"messages":[{"role":"user","content":"hello"}]
                """,
            _ => """
                "messages":[{"role":"user","content":"hello"}]
                """
        };
        var key = Key(provider);
        using var response = await host.PostAsync(route, $$"""
            {"model":"{{provider}}/vendor/Model",{{input}},"stream":{{(stream ? "true" : "false")}},
             "{{provider}}":{"native_config":{{Unknown}},"model":"wrong","stream":{{(stream ? "false" : "true")}} } }
            """, key, ("anthropic-version", "2025-01-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (upstreamRoute.EndsWith(route, StringComparison.Ordinal))
            Assert.Contains(stream && route == Messages ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests, x => x.Path is not ("/v1/models" or HyperbolicModelsPath));
        Assert.Equal(upstreamHost, sent.Host);
        Assert.Equal(upstreamRoute, sent.Path);
        Assert.Equal($"Bearer {key.Item2}", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), sent.Body["native_config"]));
        Assert.Null(sent.Body[provider]);
        if (upstreamRoute == Messages) Assert.Equal("2025-01-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("aionlabs")]
    [InlineData("hyperbolic")]
    [InlineData("aibadgr")]
    public async Task Vercel_uses_chat_bridge_and_keeps_only_selected_provider_options(string provider)
    {
        await using var host = await FixtureHost.StartAsync(ReplyToText, aionLabsHyperbolicAIBadgr: true);
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"{{provider}}/vendor/Model","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "providerMetadata":{"{{provider}}":{"native_config":{{Unknown}},"model":"wrong"},"other":{"do_not_send":true} } }
            """, Key(provider));
        var stream = await GatewayTests.Success(response);
        Assert.Contains("text-delta", stream);
        Assert.Contains("future_response", stream);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "hyperbolic" ? HyperbolicChatPath : Chat, sent.Path);
        if (provider == "hyperbolic") Assert.Equal(HyperbolicHost, sent.Host);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), sent.Body["native_config"]));
        Assert.False(sent.Body.AsObject().ContainsKey("other"));
        Assert.False(sent.Body.AsObject().ContainsKey("providerMetadata"));
    }

    [Fact]
    public async Task AionLabs_estimates_cost_from_discovery_on_a_native_usage_only_tail()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path == "/v1/models" ? FixtureHost.Json(AionModels) : FixtureHost.Sse(
            """{"id":"chat_fixture","object":"chat.completion.chunk","model":"vendor/Model","created":1,"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"chat_fixture","object":"chat.completion.chunk","model":"vendor/Model","created":1,"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6,"prompt_tokens_details":{"cached_tokens":2}},"native":{"raw":[1,null]}}""",
            "[DONE]"), aionLabsHyperbolicAIBadgr: true);
        using var response = await host.PostAsync(Chat, """
            {"model":"aionlabs/vendor/Model","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"hello"}]}
            """, AionLabs);
        var tail = Assert.Single(Frames(await GatewayTests.Success(response)), frame => frame["usage"] is not null);
        Assert.Equal(0.000013m, Price(tail["metadata"]!["gateway"]!["cost"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"raw":[1,null]}"""), tail["native"]));
    }

    [Fact]
    public async Task AIBadgr_generation_passes_raw_metadata_and_streams_completed_images_but_rejects_edits()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path == Images ? FixtureHost.Json("""
            {"created":1,"data":[{"b64_json":"AQID","diagnostics":{"values":[1,null]}}],"native":{"MixedCase":[true,null]}}
            """) : throw new InvalidOperationException(request.Path), aionLabsHyperbolicAIBadgr: true);
        using var sdk = await host.PostAsync("/api/images", $$"""
            {"model":"aibadgr/image","prompt":"Draw","providerOptions":{"aibadgr":{"native_config":{{Unknown}},"model":"wrong"},"other":{"leak":true} } }
            """, AIBadgr);
        var generated = await Body(sdk);
        Assert.Equal(1, (int?)generated["providerMetadata"]!["aibadgr"]!["data"]![0]!["diagnostics"]!["values"]![0]);
        Assert.Null(generated["providerMetadata"]!["aibadgr"]!["data"]![0]!["b64_json"]);
        var sent = Assert.Single(host.Requests);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), sent.Body!["native_config"]));
        Assert.Equal("image", (string?)sent.Body["model"]);
        Assert.False(sent.Body.AsObject().ContainsKey("leak"));

        using var native = await host.PostAsync(Images, """{"model":"aibadgr/image","prompt":"Draw","stream":true}""", AIBadgr);
        var completed = Assert.Single(Frames(await GatewayTests.Success(native)));
        Assert.Equal("image_generation.completed", (string?)completed["type"]);
        Assert.Equal("AQID", (string?)completed["b64_json"]);
        Assert.True((bool)completed["providerMetadata"]!["aibadgr"]!["native"]!["MixedCase"]![0]!);
        Assert.False(host.Requests.Last().Stream);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"aibadgr/image","prompt":"Draw","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, AIBadgr);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task AIBadgr_speech_preserves_native_sse_and_only_safe_binary_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Speech, request.Path);
            if ((string?)request.Body!["stream_format"] == "sse")
                return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","native":[1,null]}""",
                    """{"type":"speech.audio.done","usage":{"input_tokens":3},"diagnostics":{"future":true}}""");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            response.Content.Headers.ContentType = new("audio/mpeg");
            response.Headers.Add("X-Request-Id", "speech-id");
            response.Headers.Add("Set-Cookie", "secret");
            return response;
        }, aionLabsHyperbolicAIBadgr: true);
        using var speech = await host.PostAsync("/api/speech", $$"""
            {"model":"aibadgr/tts","text":"hello","providerOptions":{"aibadgr":{"native_config":{{Unknown}} } } }
            """, AIBadgr);
        var audio = await Body(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        var headers = audio["providerMetadata"]!["aibadgr"]!["headers"]!.AsObject();
        Assert.Equal("speech-id", (string?)Assert.Single(headers, x => x.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.DoesNotContain(headers, x => x.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("sarah", (string?)sent.Body!["voice"]);
        Assert.Equal("mp3", (string?)sent.Body!["response_format"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Unknown), sent.Body["native_config"]));

        using var sse = await host.PostAsync(Speech, """{"model":"aibadgr/tts","input":"hello","stream_format":"sse"}""", AIBadgr);
        var frames = Frames(await GatewayTests.Success(sse));
        Assert.Equal(1, (int?)frames[0]["native"]![0]);
        Assert.True((bool)frames[1]["diagnostics"]!["future"]!);
        Assert.Equal("text/event-stream", host.Requests.Last().Headers["Accept"]);
    }

    [Fact]
    public async Task AIBadgr_transcription_reuses_native_multipart_and_the_existing_chat_audio_adapter()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Transcriptions, request.Path);
            Assert.Contains("name=model\r\n\r\nstt", request.RawBody);
            return FixtureHost.Json(Transcript);
        }, aionLabsHyperbolicAIBadgr: true);
        using var sdk = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"aibadgr/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"aibadgr":{"native_config":{{Unknown}},"model":"wrong"} } }
            """, AIBadgr);
        var transcript = await Body(sdk);
        Assert.Equal("hello", (string?)transcript["text"]);
        Assert.Equal(0.25, (double?)transcript["segments"]![0]!["startSecond"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Transcript), transcript["providerMetadata"]!["aibadgr"]));
        var sent = Assert.Single(host.Requests);
        Assert.Contains("name=native_config\r\n\r\n" + Unknown, sent.RawBody);
        Assert.DoesNotContain("wrong", sent.RawBody);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("aibadgr/stt"), "model");
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "fixture.wav");
        form.Add(new StringContent("verbose_json"), "response_format");
        using var native = await host.PostFormAsync(Transcriptions, form, AIBadgr);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Transcript), await Body(native)));

        using var chat = await host.PostAsync(Chat, """
            {"model":"aibadgr/stt","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}
            """, AIBadgr);
        Assert.Equal("hello", (string?)(await Body(chat))["choices"]![0]!["message"]!["content"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AIBadgr_transcription_streams_native_events_and_accepts_completed_json_fallback(bool sse)
    {
        await using var host = await FixtureHost.StartAsync(request => sse ? FixtureHost.Sse(
            """{"type":"transcript.text.delta","delta":"hello","native":[1,null]}""",
            """{"type":"transcript.text.done","text":"hello","future":{"x":[1,null]}}""") : FixtureHost.Json(Transcript),
            aionLabsHyperbolicAIBadgr: true);
        using var response = await host.PostAsync("/api/transcriptions/stream", $$"""
            {"model":"aibadgr/stt","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true,
             "providerOptions":{"aibadgr":{"native_config":{{Unknown}},"stream":false},"other":{"leak":true} } }
            """, AIBadgr);
        var frames = Frames(await GatewayTests.Success(response));
        Assert.Contains(frames, frame => (string?)frame["type"] == "transcript-delta" && (string?)frame["delta"] == "hello");
        Assert.Contains(frames, frame => (string?)frame["type"] == "raw");
        var finish = Assert.Single(frames, frame => (string?)frame["type"] == "finish");
        Assert.Equal(1, (int?)finish["providerMetadata"]!["aibadgr"]!["future"]!["x"]![0]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Transcriptions, sent.Path);
        Assert.Contains("name=stream\r\n\r\ntrue", sent.RawBody);
        Assert.Contains("name=native_config\r\n\r\n" + Unknown, sent.RawBody);
        Assert.DoesNotContain("leak", sent.RawBody);
    }

    private static HttpResponseMessage ReplyToText(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        (HyperbolicHost, HyperbolicModelsPath) => FixtureHost.Json(HyperbolicModels),
        (HyperbolicHost, HyperbolicChatPath) => FixtureHost.Reply(request with { Path = Chat }),
        _ => FixtureHost.Reply(request)
    };

    private static (string, string) Key(string provider) => provider switch { "aionlabs" => AionLabs, "hyperbolic" => Hyperbolic, _ => AIBadgr };
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static decimal Price(JsonNode? node) => decimal.Parse(node!.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    private static JsonNode[] Frames(string wire) => [.. wire.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!)];
}
