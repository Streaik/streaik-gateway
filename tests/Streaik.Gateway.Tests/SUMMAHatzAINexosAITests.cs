using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class SUMMAHatzAINexosAITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string NexosModels = """
        {"data":[{"id":"not-the-routing-id","nexos_model_id":"vendor/Case","name":"Nexos Chat","context_length":32000,"max_tokens":4096,
           "pricing":{"input_cost_per_token":"1e-6","output_cost_per_token":0.000002,"cache_read_cost_per_token":"0.0000002","cache_write_cost_per_token":"0.0000003"}},
           {"nexos_model_id":"still","type":"image_generation"},{"nexos_model_id":"reader","type":"text_to_speech"},
           {"nexos_model_id":"listener","type":"audio_transcription"},{"nexos_model_id":"unsupported","type":"embedding"}]}
        """;
    private const string Future = """{"values":[null,false,9007199254740993,{"empty":[]}]}""";

    [Fact]
    public async Task Discovery_uses_provider_credentials_and_preserves_native_ids_modalities_and_prices()
    {
        await using var host = await Start(Models);
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(unconfigured))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("summa"), Key("hatzai"), Key("nexosai"));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("SUMMA Chat", (string?)models["summa/vendor/Case"]!["name"]);
        Assert.Equal("Hatz Dev", (string?)models["hatzai/vendor/Case"]!["owned_by"]);
        Assert.Equal("Fallback model", (string?)models["hatzai/fallback"]!["name"]);
        var nexos = models["nexosai/vendor/Case"]!;
        Assert.Equal(32000, (int?)nexos["context_window"]);
        Assert.Equal(4096, (int?)nexos["max_tokens"]);
        Assert.Equal(0.000001m, (decimal?)nexos["pricing"]!["input"]);
        Assert.Equal(0.0000002m, (decimal?)nexos["pricing"]!["input_cache_read"]);
        Assert.Equal(0.0000003m, (decimal?)nexos["pricing"]!["input_cache_write"]);
        Assert.Equal("image", (string?)models["nexosai/still"]!["type"]);
        Assert.Equal("speech", (string?)models["nexosai/reader"]!["type"]);
        Assert.Equal("transcription", (string?)models["nexosai/listener"]!["type"]);
        Assert.DoesNotContain("nexosai/unsupported", models.Keys);
        Assert.Equal(3, host.Requests.Count);
    }

    public static IEnumerable<object[]> TextRoutes()
    {
        foreach (var provider in new[] { "summa", "hatzai", "nexosai" })
            foreach (var route in new[] { Chat, Responses, Messages, Vercel })
                foreach (var stream in route == Vercel ? new[] { true } : new[] { false, true })
                    yield return [provider, route, stream];
    }

    [Theory]
    [MemberData(nameof(TextRoutes))]
    public async Task Text_protocols_route_correctly_and_pass_through_native_json(string provider, string route, bool stream)
    {
        var upstream = provider switch
        {
            "summa" => "/api" + Chat,
            "hatzai" => route == Messages ? "/v1/anthropic/messages" : "/v1/openai/responses",
            _ => route == Vercel ? Chat : route
        };
        var foreign = provider == "hatzai" ? "summa" : "hatzai";
        await using var host = await Start(request => request.Method == "GET" ? Models(request)
            : FixtureHost.Reply(request with { Path = upstream.EndsWith("/responses", StringComparison.Ordinal) ? Responses
                : upstream.EndsWith("/messages", StringComparison.Ordinal) ? Messages : Chat }));
        var input = GatewayTests.Request(route, provider + "/vendor/Case", stream);
        var options = new JsonObject { [provider] = JsonNode.Parse($$$"""
            {"future_option":{{{Future}}},"future_null":null,"model":"other","stream":{{{(stream ? "false" : "true")}}},
             "authorization":"spoof","input":"spoof","messages":[]}
            """), [foreign] = JsonNode.Parse("""{"other_provider_option":true}""") };
        if (provider == "hatzai")
        {
            options[provider]!["harness"] = JsonNode.Parse("""{"tools":[{"type":"future_tool","config":{}}]}""");
            options[provider]!["conversation_id"] = "conv-42";
            options[provider]!["metadata"] = JsonNode.Parse("""{"owner":"app"}""");
            if (route == Chat) input["direct_option"] = "raw";
        }
        input[route == Vercel ? "providerMetadata" : "providerOptions"] = options;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider), Key(foreign), ("anthropic-beta", "fixture-beta"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains(route == Messages && provider != "summa" && stream ? "future_content" : "future_response", result);
        var request = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Host(provider), request.Host);
        Assert.Equal(upstream, request.Path);
        AssertAuth(request, provider);
        Assert.Equal(stream, request.Stream);
        var body = request.Body!;
        Assert.Equal("vendor/Case", (string?)body["model"]);
        Assert.Equal(stream, (bool?)body["stream"]);
        Assert.Equal(Future, body["future_option"]?.ToJsonString());
        Assert.True(body.AsObject().ContainsKey("future_null"));
        Assert.Null(body["future_null"]);
        Assert.Null(body[provider]);
        Assert.Null(body["authorization"]);
        Assert.Null(body["other_provider_option"]);
        Assert.True(body["tools"] is null or JsonArray { Count: 0 });
        if (provider == "hatzai")
        {
            Assert.Equal("conv-42", (string?)body["conversation_id"]);
            Assert.Equal("future_tool", (string?)body["harness"]?["tools"]?[0]?["type"]);
            Assert.Equal("app", (string?)body["metadata"]?["owner"]);
            if (route == Chat) Assert.Equal("raw", (string?)body["direct_option"]);
        }
        if (route == Messages && provider != "summa")
        {
            Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", request.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData("""{"type":"function","function":{"name":"lookup","future":[null,42]}}""", """{"type":"function","name":"lookup","function":{"future":[null,42]}}""")]
    [InlineData("""{"type":"function","name":"lookup","future":[false]}""", """{"type":"function","name":"lookup","future":[false]}""")]
    [InlineData("""{"type":"future_choice","config":[0,null]}""", """{"type":"future_choice","config":[0,null]}""")]
    [InlineData("\"none\"", "\"none\"")]
    public async Task Hatz_preserves_explicit_tool_choice_without_enabling_or_removing_tools(string choice, string expected)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Responses }));
        var input = GatewayTests.Request(Chat, "hatzai/vendor/Case", false);
        input["tool_choice"] = JsonNode.Parse(choice);
        input["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]""");
        using var response = await host.PostAsync(Chat, input.ToJsonString(), Key("hatzai"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), sent["tool_choice"]), sent.ToJsonString());
        Assert.Equal("lookup", (string?)Assert.Single(sent["tools"]!.AsArray())!["name"]);
    }

    [Fact]
    public async Task Nexos_images_are_inline_by_default_and_every_batch_item_emits_a_completion()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example")
            {
                Assert.Equal("/image.png?token=asset-private", request.Path);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("x-api-key"));
                return Bytes("image/png");
            }
            AssertAuth(request, "nexosai");
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.Equal("still", (string?)request.Body!["model"]);
            Assert.Equal("b64_json", (string?)request.Body["response_format"]);
            Assert.Equal("natural", (string?)request.Body["style"]);
            Assert.Equal(Future, request.Body["future_option"]?.ToJsonString());
            Assert.Null(request.Body["stream"]);
            Assert.Null(request.Body["seed"]);
            return FixtureHost.Json("""
                {"created":1,"data":[{"url":"https://media.example/image.png?token=asset-private","native_index":1},{"b64_json":"BAUG"}],
                "trace":{"step":[null,7]},"usage":{"input_tokens":3,"output_tokens":4,"total_tokens":7},"api_key":"fixture-nexosai"}
                """);
        });
        using var sdk = await host.PostAsync("/api/images", $$$"""
            {"model":"nexosai/still","prompt":"draw","n":2,"seed":42,"aspectRatio":"16:9",
             "files":[{"type":"url","url":"https://input.example/source.png"}],
             "providerOptions":{"nexosai":{"style":"natural","future_option":{{{Future}}} } } }
            """, Key("nexosai"));
        var output = await Read(sdk);
        Assert.Equal("data:image/png;base64,AQID", (string?)output["images"]![0]);
        Assert.Equal(1, (int?)output["providerMetadata"]!["nexosai"]!["data"]![0]!["native_index"]);
        Assert.Equal(7, (int?)output["usage"]!["totalTokens"]);
        Assert.Contains("aspectRatio", output["warnings"]!.ToJsonString());
        Assert.DoesNotContain("asset-private", output.ToJsonString());
        Assert.DoesNotContain("fixture-nexosai", output.ToJsonString());

        using var stream = await host.PostAsync("/v1/images/generations", $$$"""
            {"model":"nexosai/still","prompt":"draw","n":2,"stream":true,
             "nexosai":{"style":"natural","future_option":{{{Future}}}}}
            """, Key("nexosai"));
        var frames = GatewayTests.StreamParts(await GatewayTests.Success(stream)).ToArray();
        Assert.Equal(new[] { "AQID", "BAUG" }, frames.Select(frame => (string?)frame["b64_json"]));
        Assert.All(frames, frame => Assert.Equal(7, (int?)frame["providerMetadata"]?["nexosai"]?["trace"]?["step"]?[1]));

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"nexosai/still","prompt":"edit","images":[{"image_url":"https://input.example/source.png"}]}
            """, Key("nexosai"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Nexos_speech_frames_binary_audio_and_exposes_safe_headers()
    {
        await using var host = await Start(request =>
        {
            AssertAuth(request, "nexosai");
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("reader", (string?)request.Body!["model"]);
            Assert.Equal("hi", (string?)request.Body["input"]);
            Assert.Equal("v1", (string?)request.Body["voice"]);
            Assert.Equal("wav", (string?)request.Body["response_format"]);
            Assert.Equal(Future, request.Body["native"]?.ToJsonString());
            Assert.Null(request.Body["stream_format"]);
            Assert.False(request.Stream);
            var reply = Bytes("audio/wav");
            reply.Headers.Add("x-request-id", "speech-42");
            reply.Headers.Add("Set-Cookie", "private=1");
            return reply;
        });
        using var sdk = await host.PostAsync("/api/speech", $$$"""
            {"model":"nexosai/reader","text":"hi","voice":"v1","outputFormat":"wav","instructions":"use a whisper","language":"en",
             "providerOptions":{"nexosai":{"native":{{{Future}}} } } }
            """, Key("nexosai"));
        var output = await Read(sdk);
        Assert.Equal("AQID", (string?)output["audio"]?["base64"]);
        Assert.Contains("instructions", output["warnings"]!.ToJsonString());
        Assert.Contains("speech-42", output.ToJsonString());
        Assert.DoesNotContain("private=1", output.ToJsonString());

        using var stream = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"nexosai/reader","input":"hi","voice":"v1","response_format":"wav","stream_format":"sse",
             "nexosai":{"native":{{{Future}}}}}
            """, Key("nexosai"));
        var frames = GatewayTests.StreamParts(await GatewayTests.Success(stream)).ToArray();
        Assert.Equal("AQID", (string?)frames[0]["audio"]);
        Assert.Equal("speech.audio.done", (string?)frames[^1]["type"]);
        Assert.Contains("speech-42", frames[^1].ToJsonString());
    }

    [Fact]
    public async Task Nexos_transcription_preserves_multipart_options_raw_metadata_and_completion_events()
    {
        await using var host = await Start(request =>
        {
            AssertAuth(request, "nexosai");
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.StartsWith("multipart/form-data", request.ContentType);
            Assert.Contains("audio.wav", request.RawBody);
            Assert.Contains("listener", request.RawBody);
            Assert.Contains("timestamp_granularities[]", request.RawBody);
            Assert.Contains("word", request.RawBody);
            Assert.Contains(Future, request.RawBody);
            Assert.DoesNotContain("spoof", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            var reply = FixtureHost.Json("""
                {"text":"hello","language":"en","duration":1.25,"segments":[{"start":0,"end":1.25,"text":"hello","future":true}],
                 "trace":{"values":[null,false,9007199254740993]},"authorization":"fixture-nexosai"}
                """);
            reply.Headers.Add("x-request-id", "stt-42");
            return reply;
        });
        using var verbose = await Transcribe(host, false);
        var body = await Read(verbose);
        Assert.True((bool?)body["segments"]![0]!["future"]);
        Assert.Equal(9007199254740993L, (long?)body["trace"]!["values"]![2]);
        Assert.Null(body["authorization"]);
        using var stream = await Transcribe(host, true);
        var done = GatewayTests.StreamParts(await GatewayTests.Success(stream)).Last();
        Assert.Equal("transcript.text.done", (string?)done["type"]);
        Assert.Equal("hello", (string?)done["text"]);
        var metadata = done["providerMetadata"]!["nexosai"]!;
        Assert.Contains("stt-42", metadata["headers"]!.ToJsonString());
        Assert.Null(metadata["authorization"]);

        using var sdk = await host.PostAsync("/api/transcriptions", $$$"""
            {"model":"nexosai/listener","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"nexosai":{"timestamp_granularities":["word"],"native":{{{Future}}} } } }
            """, Key("nexosai"));
        var output = await Read(sdk);
        Assert.Equal("hello", (string?)output["text"]);
        Assert.Equal(9007199254740993L, (long?)output["providerMetadata"]!["nexosai"]!["trace"]!["values"]![2]);
    }

    private static async Task<HttpResponseMessage> Transcribe(FixtureHost host, bool stream)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "audio.wav");
        form.Add(new StringContent("nexosai/listener"), "model");
        form.Add(new StringContent(stream ? "json" : "verbose_json"), "response_format");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        if (stream) form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$$"""{"nexosai":{"native":{{{Future}}},"model":"spoof","file":"spoof","response_format":"spoof"}}"""), "providerOptions");
        return await host.PostFormAsync("/v1/audio/transcriptions", form, Key("nexosai"));
    }

    private static HttpResponseMessage Models(FixtureHost.UpstreamRequest request)
    {
        var provider = request.Host switch { "ai.hatz.ai" => "hatzai", "api.nexos.ai" => "nexosai", _ => "summa" };
        Assert.Equal(Host(provider), request.Host);
        AssertAuth(request, provider);
        return (provider, request.Path) switch
        {
            ("summa", "/api/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Case","display_name":"SUMMA Chat"}]}"""),
            ("hatzai", "/v1/chat/models") => FixtureHost.Json("""
                {"models":[{"name":"vendor/Case","display_name":"Hatz Chat","developer":"Hatz Dev"},
                 {"id":"fallback","display_name":"Fallback model"},{"name":"vendor/Case"},{"name":"inactive","active":false}]}
                """),
            ("nexosai", "/v1/models") => FixtureHost.Json(NexosModels),
            _ => throw new InvalidOperationException(request.Path)
        };
    }

    private static string Host(string provider) => provider switch
    {
        "summa" => "alpha.backend.summachat.com", "hatzai" => "ai.hatz.ai", _ => "api.nexos.ai"
    };

    private static void AssertAuth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal(provider == "hatzai" ? null : "Bearer fixture-" + provider, request.Headers.GetValueOrDefault("Authorization"));
        Assert.Equal(provider == "hatzai" ? "fixture-hatzai" : null, request.Headers.GetValueOrDefault("x-api-key"));
        Assert.DoesNotContain(request.Headers.Keys, name => new[] { "summa", "hatzai", "nexosai" }
            .Any(id => name.Equals(Key(id).Item1, StringComparison.OrdinalIgnoreCase)));
    }

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"fixture-{provider}");

    private static HttpResponseMessage Bytes(string mediaType) => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } } };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddSUMMA().AddHatzAI().AddNexosAI(),
            additionalHttpClients: ["summa", "hatzai", "nexosai", "nexosai-assets"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
