using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class MiniMaxFastRouterTests
{
    private static readonly (string, string) MiniMaxKey = ("x-minimax-key", "fixture-minimax");
    private static readonly (string, string) FastKey = ("x-fastrouter-key", "fixture-fastrouter");
    private const string FastCatalog = """
        {"data":[
          {"id":"google/gemini-decision-2","architecture":{"output_modalities":["decisions"]},"models_extra_params":{"category":["Decisions"]},"supported_parameters":["input","questions"],"pricing":{"prompt":"0.0000001","completion":"0"}},
          {"id":"typesafe/jev-latest","architecture":{"output_modalities":["decisions"]},"supported_parameters":["state","questions"],"pricing":{"prompt":"0.000000042","completion":"0"}},
          {"id":"openai/gpt-6-luna","architecture":{"output_modalities":["text"]},"pricing":{"prompt":"0.0000001","completion":"0.0000005"}},
          {"id":"elevenlabs/eleven-flash-v2","architecture":{"input_modalities":["text"],"output_modalities":["audio"]},"models_extra_params":{"category":["Text to Speech"]},"pricing":{"prompt":"0.00004","completion":"0"}},
          {"id":"sarvam/bulbul:v2","architecture":{"input_modalities":["text"],"output_modalities":["audio"]},"supported_parameters":["speaker","output_audio_codec"],"pricing":{"prompt":"0.000015","completion":"0"}},
          {"id":"elevenlabs/music-v2","architecture":{"input_modalities":["text"],"output_modalities":["audio"]},"models_extra_params":{"category":["Music Generation"]},"supported_parameters":["music_length_ms","output_format"]}
        ]}
        """;

    [Fact]
    public async Task FastRouter_discovers_speech_and_decisions_without_sending_credentials()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("GET", "api.fastrouter.ai", "/api/v1/models"), (request.Method, request.Host, request.Path));
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json(FastCatalog);
        });
        using var response = await host.GetAsync("/v1/models", FastKey);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode Row(string id, string type) => Assert.Single(rows, row => (string?)row?["id"] == "fastrouter/" + id && (string?)row?["type"] == type)!;
        Assert.NotNull(Row("typesafe/jev-latest", "decision")["pricing"]);
        Assert.NotNull(Row("google/gemini-decision-2", "decision")["pricing"]);
        _ = Row("openai/gpt-6-luna", "language");
        Assert.Null(Row("openai/gpt-6-luna", "decision")["pricing"]);
        Assert.NotNull(Row("elevenlabs/eleven-flash-v2", "speech")["pricing"]);
        Assert.Null(Row("sarvam/bulbul:v2", "speech")["pricing"]);
        Assert.DoesNotContain(rows, row => (string?)row?["id"] == "fastrouter/elevenlabs/music-v2" && (string?)row?["type"] == "speech");
        using var chat = await host.PostAsync("/api/chat", """{"model":"fastrouter/typesafe/jev-latest","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"test"}]}]}""", FastKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, chat.StatusCode);
        Assert.All(host.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Theory]
    [InlineData("/api/speech")]
    [InlineData("/api/speech/stream")]
    [InlineData("/v1/audio/speech")]
    [InlineData("/api/chat")]
    public async Task FastRouter_speech_keeps_model_options_and_observes_reported_usage(string route)
    {
        var writer = new ReceiptWriter();
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return FixtureHost.Json(FastCatalog);
            Assert.Equal("/api/v1/audio/speech", request.Path);
            Assert.Equal("sarvam/bulbul:v2", (string?)request.Body!["model"]);
            Assert.Equal("hello", (string?)request.Body["input"]);
            Assert.Equal("mp3", (string?)request.Body["output_audio_codec"]);
            Assert.Equal("en-IN", (string?)request.Body["target_language_code"]);
            Assert.Equal("native-voice", (string?)request.Body["speaker"]);
            Assert.Null(request.Body["stream_format"]);
            Assert.Null(request.Body["response_format"]);
            return FixtureHost.Json("""{"model":"sarvam/bulbul:v2","provider":"sarvam","audios":["AQID"],"usage":{"prompt_tokens":12,"total_tokens":12,"cost":0,"chat_id":"fr_speech"}}""");
        }, writer);
        var body = route switch
        {
            "/api/speech" => """{"model":"fastrouter/sarvam/bulbul:v2","text":"hello","voice":"common-voice","outputFormat":"wav","providerOptions":{"fastrouter":{"speaker":"native-voice","target_language_code":"en-IN","output_audio_codec":"mp3"}}}""",
            "/api/speech/stream" => """{"model":"fastrouter/sarvam/bulbul:v2","text":[{"type":"text","text":"hello"}],"voice":"common-voice","outputFormat":{"type":"wav"},"providerOptions":{"fastrouter":{"speaker":"native-voice","target_language_code":"en-IN","output_audio_codec":"mp3"}}}""",
            "/api/chat" => """{"model":"fastrouter/sarvam/bulbul:v2","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"fastrouter":{"speaker":"native-voice","target_language_code":"en-IN","output_audio_codec":"mp3"}}}""",
            _ => """{"model":"fastrouter/sarvam/bulbul:v2","input":"hello","voice":"common-voice","response_format":"wav","stream_format":"sse","speaker":"native-voice","target_language_code":"en-IN","output_audio_codec":"mp3"}"""
        };
        using var response = await host.PostAsync(route, body, FastKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("fr_speech", wire);
        var receipt = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0m, receipt.Cost);
        Assert.Equal(12, receipt.InputTokens);
        Assert.Equal(route, receipt.Endpoint);
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task FastRouter_decisions_preserves_Refusals_and_models_and_meters_cost(bool sdk, bool reported)
    {
        var writer = new ReceiptWriter();
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") return FixtureHost.Json(FastCatalog);
            Assert.Equal("/api/v1/decisions", request.Path);
            Assert.Equal("Bearer fixture-fastrouter", request.Headers["Authorization"]);
            if (sdk)
            {
                Assert.Equal("google/gemini-decision-2", (string?)request.Body!["model"]);
                Assert.Equal("noul", (string?)request.Body["questions"]!["flag"]!["type"]);
                Assert.Equal("Evidence", (string?)request.Body["input"]);
                var cost = reported ? ",\"cost\":0" : "";
                return FixtureHost.Json($$$"""{"id":"fr_decision","model":"gemini-decision-2","answers":{"flag":{"type":"noul","noul":0.72}},"usage":{"total_input_tokens":21,"total_output_tokens":0,"total_tokens":21,"provider":"google","chat_id":"fr_decision"{{{cost}}}}}""");
            }
            Assert.Equal("typesafe/jev-latest", (string?)request.Body!["model"]);
            Assert.Equal("predicate", (string?)request.Body["questions"]![0]!["type"]);
            Assert.Equal("systemone", (string?)request.Body["response_format"]);
            return FixtureHost.Json("""{"id":"fr_decision","model":"jev-1.16.0","answers":{"flag":{"type":"noul","noul":0.72},"missing":{"type":""}},"usage":{"input_tokens":21,"output_tokens":6,"total_tokens":27,"provider":"typesafe","chat_id":"fr_decision","cost":0.025}}""");
        }, writer);
        var route = sdk ? "/api/decisions" : "/v1/decisions";
        using var response = await host.PostAsync(route, sdk
            ? """{"model":"fastrouter/google/gemini-decision-2","state":[{"type":"text","text":"Evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"},"missing":{"type":"boolean","instructions":"Other?"}}}"""
            : """{"model":"fastrouter/typesafe/jev-latest","input":"Evidence","questions":[{"name":"flag","type":"predicate","instructions":"Flag?"},{"name":"missing","type":"predicate","instructions":"Other?"}],"providerOptions":{"fastrouter":{"response_format":"systemone","model":"wrong"}}}""", FastKey);
        var result = await Read(response);
        Assert.Equal(sdk ? "gemini-decision-2" : "jev-1.16.0", (string?)(sdk ? result["response"]?["modelId"] : result["model"]));
        Assert.Equal("refusal", (string?)(sdk ? result["answers"]?["missing"]?["type"] : result["answers"]?[1]?["type"]));
        var expected = sdk ? reported ? 0m : .0000021m : .025m;
        Assert.Equal(expected, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);
        var receipt = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, receipt.Cost);
        Assert.Equal(21, receipt.InputTokens);
        Assert.Equal(sdk ? 0 : 6, receipt.OutputTokens);
        Assert.Equal(reported ? 1 : 2, host.Requests.Count);
    }

    [Theory]
    [InlineData("verbose_json", false)]
    [InlineData("vtt", false)]
    [InlineData("json", true)]
    public async Task MiniMax_ASR_posts_multipart_and_serves_existing_transcription_formats(string format, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.minimax.io", "/v1/speech_to_text"), (request.Host, request.Path));
            Assert.Equal("en", request.Headers["language"]);
            Assert.Contains("asr-1.0", request.RawBody);
            Assert.Contains("file", request.RawBody);
            Assert.Contains("clip.wav", request.RawBody);
            if (stream) return FixtureHost.Sse("""{"index":0,"delta":"hello","finish":false}""",
                """{"index":1,"delta":" world","finish":false}""", """{"index":2,"delta":"","finish":true,"duration":1.25}""");
            Assert.Contains(format, request.RawBody);
            Assert.Contains("timestamp_level", request.RawBody);
            if (format == "vtt") return new(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n\n00:00:00.000 --> 00:00:01.250\nhello", System.Text.Encoding.UTF8, "text/vtt") };
            return FixtureHost.Json("""{"text":"hello world","duration":1.25,"n_speakers":2,"segments":[{"id":0,"start":0.1,"end":0.6,"speaker":"S1","text":"hello"}],"trace_id":"asr-id"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("minimax/asr-1.0"), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent(format), "response_format");
        form.Add(new StringContent("word"), "timestamp_level");
        if (stream) form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, MiniMaxKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (stream) Assert.Contains("transcript.text.done", wire);
        else if (format == "vtt") Assert.Equal("text/vtt", response.Content.Headers.ContentType?.MediaType);
        else Assert.Contains("\"speaker\":\"S1\"", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/api/transcriptions")]
    [InlineData("/api/chat")]
    public async Task MiniMax_ASR_returns_native_metadata_through_generic_clients(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/speech_to_text", request.Path);
            return FixtureHost.Json("""{"text":"hello world","duration":2.5,"trace_id":"trace_asr"}""");
        });
        using var response = await host.PostAsync(route, route == "/api/chat"
            ? """{"model":"minimax/asr-1.0","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}"""
            : """{"model":"minimax/asr-1.0","audio":"AQID","mediaType":"audio/wav"}""", MiniMaxKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello world", wire);
        Assert.Contains("trace_asr", wire);
        Assert.Contains("cost", wire);
    }

    [Fact]
    public async Task MiniMax_ASR_SDK_stream_returns_deltas_raw_chunks_and_billable_duration()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/speech_to_text", request.Path);
            Assert.Contains("stream", request.RawBody);
            return FixtureHost.Sse("""{"index":0,"delta":"hello","finish":false}""",
                """{"index":1,"delta":" world","finish":false}""", """{"index":2,"delta":"","finish":true,"duration":1.25}""");
        });
        using var response = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"minimax/asr-1.0","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, MiniMaxKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(" world", wire);
        Assert.Contains("\"type\":\"raw\"", wire);
        Assert.Contains("\"durationInSeconds\":1.25", wire);
        Assert.Contains("\"audio_seconds\":1.25", wire);
    }

    [Fact]
    public async Task MiniMax_H3_image_usage_uses_modality_rates_and_the_documented_4K_discount()
    {
        var writer = new ReceiptWriter();
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.Equal("MiniMax-H3-Image-Highspeed", (string?)request.Body!["model"]);
            Assert.Equal("4096x4096", (string?)request.Body["size"]);
            Assert.Equal("b64_json", (string?)request.Body["response_format"]);
            return FixtureHost.Json("""
                {"created":1,"data":[{"b64_json":"AQID","size":"4096x4096"}],"output_format":"png",
                 "usage":{"generated_images":1,"total_tokens":300,"input_tokens":100,"output_tokens":200,
                   "input_tokens_details":{"text_tokens":100,"image_tokens":0},"output_tokens_details":{"image_tokens":200}}}
                """);
        }, writer);
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"minimax/MiniMax-H3-Image-Highspeed","prompt":"draw","size":"4096x4096","response_format":"b64_json"}
            """, MiniMaxKey);
        Assert.Equal("AQID", (string?)(await Read(response))["data"]?[0]?["b64_json"]);
        Assert.Equal(.000875m, (await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5))).Cost);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task FastRouter_preserves_a_native_routing_error_without_a_billing_lookup()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/decisions", request.Path);
            return FixtureHost.Json("""{"error":"Model not available"}""", HttpStatusCode.BadRequest);
        });
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"fastrouter/unknown/model","input":"Evidence","questions":[{"type":"predicate","instructions":"Flag?"}]}
            """, FastKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Model not available", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond, ReceiptWriter? writer = null)
        => FixtureHost.StartAsync(respond, services =>
        {
            services.AddMiniMax().AddFastRouter();
            if (writer is not null) services.AddSingleton<IUsageWriter>(writer).AddSingleton<IUsageUserIdResolver, ReceiptUser>().AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["minimax", "minimax-assets", "fastrouter", "fastrouter-assets"], configureApp: app => app.Use((context, next) =>
        {
            context.User = new(new ClaimsIdentity([], "fixture"));
            return next(context);
        }));

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class ReceiptUser : IUsageUserIdResolver
    {
        public string? Resolve(ClaimsPrincipal? principal) => "fixture-user";
    }

    private sealed class ReceiptWriter : IUsageWriter
    {
        internal TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(UsageRecord record, CancellationToken ct)
        {
            First.TrySetResult(record);
            return Task.CompletedTask;
        }
    }
}
