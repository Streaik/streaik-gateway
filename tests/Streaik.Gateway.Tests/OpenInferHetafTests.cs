using System.Net;
using System.Text.Json.Nodes;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class OpenInferHetafTests
{
    private static readonly (string, string) Infer = ("X-OpenInfer-Key", "pk_fixture");
    private static readonly (string, string) Hetaf = ("X-Hetaf-Key", "hetaf-fixture");
    private const string ChatPath = "/v1/chat/completions";
    private const string Models = """{"object":"list","data":[{"id":"@oi/Qwen3.5-9B","type":"text_gen"},{"id":"z-image","type":"image_gen"}]}""";
    private const string Transcript = """{"request_id":"stt-1","transcript":"Hello","language":"en","model":"hetaf-stt","duration_seconds":2.4,"confidence":0.97,"credits_charged":0.0012}""";
    private const string Chunk = """{"id":"c","object":"chat.completion.chunk","created":1,"model":"fixture","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":null}]}""";
    private const string Stop = """{"id":"c","object":"chat.completion.chunk","created":1,"model":"fixture","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
    private const string Usage = """{"id":"c","object":"chat.completion.chunk","created":1,"model":"fixture","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":4}}}""";
    private static Task<FixtureHost> Host(Func<UpstreamRequest, HttpResponseMessage> handler)
        => StartAsync(handler, vidModelOpenInferHetaf: true);

    [Fact]
    public async Task Discovery_is_authenticated_key_scoped_and_excludes_non_inference_services()
    {
        await using var host = await Host(r => r.Path switch
        {
            "/v1/models" when r.Headers["Authorization"] == "Bearer pk_other" => Json("""{"data":[{"id":"@alias/name","type":"text_gen"}]}"""),
            "/v1/models" => Json(Models),
            "/api/v1/models" => Json("""
                {"object":"list","data":[{"id":"hetaf-chat","service":"llm","languages":["ar","en"],"pricing":{"currency":"SAR","input_credits_per_million_tokens":1.148514}},
                {"id":"hetaf-chat-pro","service":"llm"},{"id":"hetaf-tts","service":"tts"},{"id":"hetaf-stt","service":"stt"},{"id":"hetaf-stt-saudi","service":"stt"},{"id":"inbox"}]}
                """),
            "/api/v1/voices" => Json("""{"object":"list","data":[{"id":"ar-EG-salma","name":"Salma","accent":"egyptian","languages":["ar"],"engines":["hetaf"]}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Infer, Hetaf);
        var wire = await Success(response);
        var list = JsonNode.Parse(wire)!["data"]!.AsArray();
        Check("openinfer/@oi/Qwen3.5-9B", "language");
        Check("openinfer/z-image", "image");
        Check("hetaf/hetaf-chat", "language");
        Check("hetaf/hetaf-chat-pro", "language");
        Check("hetaf/hetaf-tts", "speech");
        Check("hetaf/hetaf-stt", "transcription");
        Check("hetaf/hetaf-stt-saudi", "transcription");
        Check("hetaf/hetaf-tts/ar-EG-salma", "speech");
        Assert.Contains("\"voice\"", wire);
        Assert.DoesNotContain("inbox", wire);
        Assert.DoesNotContain("1.148514", wire);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal(r.Host == "api.openinfer.ai" ? "Bearer pk_fixture" : "Bearer hetaf-fixture", r.Headers["Authorization"]));
        using var other = await host.GetAsync("/v1/models", ("X-OpenInfer-Key", "pk_other"));
        var second = await Success(other);
        Assert.Contains("openinfer/@alias/name", second);
        Assert.DoesNotContain("z-image", second);
        Assert.DoesNotContain("hetaf/", second);

        void Check(string id, string type) => Assert.Contains(list, item => (string?)item!["id"] == id && (string?)item["type"] == type);
    }

    [Theory]
    [InlineData(ChatPath, false)]
    [InlineData(ChatPath, true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task OpenInfer_preserves_native_protocol_usage_and_stream_termination(string route, bool stream)
    {
        await using var host = await Host(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            var reply = r.Path != ChatPath ? Reply(r) : r.Stream ? Sse(Chunk, Stop, Usage, "[DONE]") : Json("""
                {"id":"c","object":"chat.completion","created":1,"model":"@alias/name","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":4}}}
                """);
            reply.Headers.Add("x-request-id", "oi-123");
            return reply;
        });
        var request = Request(route, "openinfer/@alias/name", stream);
        using var response = await host.PostAsync(route, request.ToJsonString(), Infer);
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("oi-123", wire);
        Assert.Contains(route == ChatPath ? "\"cached_tokens\":4" : route == "/v1/messages" ? "\"cache_read_input_tokens\":2" : "\"total_tokens\":11", wire);
        Assert.DoesNotContain("\"cost\":", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("api.openinfer.ai", sent.Host);
        Assert.Equal(route, sent.Path);
        Assert.Equal("Bearer pk_fixture", sent.Headers["Authorization"]);
        Assert.Equal("@alias/name", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        if (route == ChatPath && stream) Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
        if (route == "/v1/responses" && stream) { Assert.Contains("response.completed", wire); Assert.DoesNotContain("[DONE]", wire); }
        if (route == "/v1/messages" && stream) Assert.Contains("message_stop", wire);
    }

    [Fact]
    public async Task OpenInfer_final_error_frame_ends_chat_without_done()
    {
        await using var host = await Host(r => r.Path == "/v1/models" ? Json(Models) : Sse(Chunk,
            """{"error":{"type":"server_error","message":"capacity exhausted","code":"model_at_capacity"}}"""));
        using var response = await host.PostAsync(ChatPath, Request(ChatPath, "openinfer/@oi/Qwen3.5-9B", true).ToJsonString(), Infer);
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("model_at_capacity", wire);
        Assert.DoesNotContain("[DONE]", wire);
    }

    [Fact]
    public async Task OpenInfer_embeddings_use_the_standard_contract_without_extra_fields()
    {
        await using var host = await Host(r => Json("""{"object":"list","model":"@alias/name","data":[{"object":"embedding","index":0,"embedding":[0.125,0.5]}],"usage":{"prompt_tokens":7,"total_tokens":7}}"""));
        using var response = await host.PostAsync("/v1/embeddings", """{"model":"openinfer/@alias/name","input":"test"}""", Infer);
        var wire = await Success(response);
        Assert.Contains("0.125", wire);
        Assert.Contains("\"total_tokens\":7", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", sent.Path);
        Assert.Equal("Bearer pk_fixture", sent.Headers["Authorization"]);
        Assert.Equal("@alias/name", (string?)sent.Body!["model"]);
        Assert.Null(sent.Body["stream"]);
    }

    [Theory]
    [InlineData("/v1/images/generations")]
    [InlineData("/api/chat")]
    public async Task OpenInfer_image_routes_return_one_inline_png(string route)
    {
        await using var host = await Host(r => r.Path switch
        {
            "/v1/models" => Json(Models),
            "/v1/images/generations" => Json("""{"created":1754000000,"data":[{"b64_json":"iVBORw0KGgo="}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var request = route == "/api/chat" ? Request(route, "openinfer/z-image", true) : new JsonObject { ["model"] = "openinfer/z-image", ["prompt"] = "hello" };
        request[route == "/api/chat" ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"openinfer":{"steps":4,"seed":0}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Infer);
        Assert.Contains("iVBORw0KGgo=", await Success(response));
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/images/generations");
        Assert.Equal(4, (int?)sent.Body!["steps"]);
        Assert.Equal(0, (int?)sent.Body["seed"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.Equal(1, (int?)sent.Body["n"]);
        Assert.Equal("Bearer pk_fixture", sent.Headers["Authorization"]);
    }

    [Theory]
    [InlineData(ChatPath)]
    [InlineData("/api/chat")]
    public async Task Hetaf_chat_stream_uses_standard_token_usage_only(string route)
    {
        await using var host = await Host(_ => Sse(Chunk, Stop, Usage, "[DONE]"));
        using var response = await host.PostAsync(route, Request(route, "hetaf/hetaf-chat-pro", true).ToJsonString(), Hetaf);
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("credits_charged", wire);
        if (route == ChatPath) Assert.Contains("\"total_tokens\":11", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/chat/completions", sent.Path);
        Assert.True(sent.Stream);
        Assert.Equal("Bearer hetaf-fixture", sent.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("/v1/audio/speech")]
    [InlineData("/api/speech")]
    [InlineData("/api/chat")]
    public async Task Hetaf_speech_preserves_binary_wav_and_fractional_charge(string route)
    {
        var bytes = "RIFF\0\0\0\0WAVE"u8.ToArray();
        await using var host = await Host(_ => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("audio/wav") } },
            Headers = { { "X-Hetaf-Credits-Charged", "0.00095625" }, { "X-Request-Id", "wav-1" } }
        });
        var input = route switch
        {
            "/api/chat" => Request(route, "hetaf/hetaf-tts/ar-EG-salma", true).ToJsonString(),
            "/api/speech" => """{"model":"hetaf/hetaf-tts/ar-EG-salma","text":"Welcome","language":"ar","outputFormat":"wav"}""",
            _ => """{"model":"hetaf/hetaf-tts","input":"Welcome","language":"en","response_format":"wav"}"""
        };
        using var response = await host.PostAsync(route, input, Hetaf);
        if (route == "/v1/audio/speech")
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("0.00095625", response.Headers.GetValues("X-Hetaf-Credits-Charged").Single());
            Assert.Equal("wav-1", response.Headers.GetValues("X-Request-Id").Single());
        }
        else
        {
            var wire = await Success(response);
            Assert.Contains(Convert.ToBase64String(bytes), wire);
            Assert.Contains("0.00095625", wire);
            Assert.DoesNotContain("\"currency\"", wire);
            Assert.DoesNotContain("\"cost\"", wire);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/tts", sent.Path);
        Assert.Equal("api.hetaf.ai", sent.Host);
        Assert.Equal("Bearer hetaf-fixture", sent.Headers["Authorization"]);
        Assert.Equal("hetaf-tts", (string?)sent.Body!["model"]);
        Assert.Equal("wav", (string?)sent.Body["format"]);
        Assert.Equal(route == "/v1/audio/speech" ? null : "ar-EG-salma", (string?)sent.Body["voice"]);
        Assert.Equal(route == "/v1/audio/speech" ? "en" : "ar", (string?)sent.Body["language"]);
        Assert.Null(sent.Body["input"]);
    }

    [Theory]
    [InlineData("audio/wav")]
    [InlineData("audio/ogg")]
    [InlineData("audio/webm")]
    public async Task Hetaf_raw_audio_preserves_mime_transcript_and_SAR_without_pricing(string mime)
    {
        await using var host = await Host(_ => Json(Transcript));
        using var form = new MultipartFormDataContent { { new StringContent("hetaf/hetaf-stt"), "model" }, { new StringContent("en"), "language" },
            { new ByteArrayContent("abc"u8.ToArray()) { Headers = { ContentType = new(mime) } }, "file", "audio" } };
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Hetaf);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Transcript), JsonNode.Parse(await Success(native))));
        using var sdk = await host.PostAsync("/api/transcriptions", $$$"""{"model":"hetaf/hetaf-stt","audio":"YWJj","mediaType":"{{{mime}}}","providerOptions":{"hetaf":{"language":"en"}} }""", Hetaf);
        var wire = await Success(sdk);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal("Hello", (string?)result["text"]);
        Assert.Equal(2.4, (double?)result["durationInSeconds"]);
        Assert.Equal(0.97, (double?)result["providerMetadata"]!["hetaf"]!["confidence"]);
        Assert.Equal(0.0012m, (decimal?)result["providerMetadata"]!["hetaf"]!["credits_charged"]);
        Assert.DoesNotContain("\"cost\"", wire);
        Assert.DoesNotContain("\"currency\"", wire);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal("/api/v1/stt?language=en&model=hetaf-stt", r.Path);
            Assert.Equal("Bearer hetaf-fixture", r.Headers["Authorization"]);
            Assert.Equal(mime, r.ContentType);
            Assert.Equal("abc", r.RawBody);
        });
    }

    [Fact]
    public async Task Hetaf_Saudi_transcription_defaults_to_Arabic_on_the_chat_bridge()
    {
        await using var host = await Host(_ => Json("""{"request_id":"sa-1","model":"hetaf-stt-saudi","language":"ar","transcript":"مرحبا","duration_seconds":1.25,"confidence":0.98,"credits_charged":0.000625}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"hetaf/hetaf-stt-saudi","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/ogg","url":"data:audio/ogg;base64,YWJj"}]}]}
            """, Hetaf);
        var wire = await Success(response);
        Assert.Contains("0.000625", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/stt?language=ar&model=hetaf-stt-saudi", sent.Path);
        Assert.Equal("abc", sent.RawBody);
    }

    [Fact]
    public async Task Invalid_audio_and_image_requests_do_not_reach_upstream()
    {
        await using var host = await Host(r => throw new InvalidOperationException(r.Path));
        using var speech = await host.PostAsync("/v1/audio/speech", $$"""{"model":"hetaf/hetaf-tts","input":"{{new string('x', 5001)}}"}""", Hetaf);
        using var stt = await host.PostAsync("/api/transcriptions", """{"model":"hetaf/hetaf-stt-saudi","audio":"YWJj","mediaType":"audio/wav","providerOptions":{"hetaf":{"language":"en"}}}""", Hetaf);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"openinfer/z-image","prompt":"test","steps":9}""", Infer);
        foreach (var response in new[] { speech, stt, image }) Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }
}
