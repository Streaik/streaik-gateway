using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class LyravoxInferenceAPIsTests
{
    private const string ChatModel = "inferenceapis/openai/gpt-oss-120b";
    private const string SpeechModel = "inferenceapis/hexgrad/Kokoro-82M";
    private const string TranscriptModel = "inferenceapis/openai/whisper-large-v3";
    private const string PublicCatalog = """
        {"object":"list","data":[
          {"id":"gpt-oss-120b","canonical":"openai/gpt-oss-120b","type":"chat"},
          {"id":"openai/gpt-oss-120b","canonical":"openai/gpt-oss-120b","type":"chat","context_length":131072,
           "pricing":{"input":0.05,"cached_input":0.025,"output":0.22,"unit":"USD per 1M tokens"}},
          {"id":"tts-1","canonical":"hexgrad/Kokoro-82M","type":"tts"},
          {"id":"hexgrad/Kokoro-82M","canonical":"hexgrad/Kokoro-82M","type":"tts",
           "pricing":{"price":4.8,"unit":"USD per 1M characters"}},
          {"id":"openai/whisper-large-v3","canonical":"openai/whisper-large-v3","type":"stt","aliases":["whisper-1"]},
          {"id":"Qwen/Qwen3-Reranker-8B","canonical":"Qwen/Qwen3-Reranker-8B","type":"rerank"},
          {"id":"BAAI/bge-m3","canonical":"BAAI/bge-m3","type":"embedding"},
          {"id":"fixture/other-speech","canonical":"fixture/other-speech","type":"tts"}]}
        """;
    private const string ChatUsage = """
        {"prompt_tokens":75,"completion_tokens":125,"total_tokens":200,"prompt_tokens_details":{"cached_tokens":66},"completion_tokens_details":{"reasoning_tokens":110},"cost":0.0025}
        """;

    [Fact]
    public async Task Discovery_deduplicates_models_and_keeps_native_voice_shortcuts()
    {
        await using var host = await Start(request => request switch
        {
            { Path: "/api/v1/models" } => FixtureHost.Json("""
                {"data":[{"id":"lyravox-tts"},{"id":"lyravox-tts-v2"},{"id":"lyravox-tts-v1"},{"id":"lyravox-tts-calm"},{"id":"lyravox-tts-expressive"}]}
                """),
            { Path: "/api/v1/voices" } => FixtureHost.Json("""
                {"voices":[{"id":"preset-aria","name":"Aria","language":"en","description":"Warm, clear narrator"},{"id":"preset-aria"}]}
                """),
            { Path: "/v1/models" } => FixtureHost.Json(PublicCatalog),
            { Path: var path } when path.StartsWith("/v1/voices?model=hexgrad", StringComparison.Ordinal) => FixtureHost.Json("""{"voices":["af_heart","af_heart"]}"""),
            { Path: var path } when path.StartsWith("/v1/voices?model=fixture", StringComparison.Ordinal) => FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", LyravoxKey, InferenceKey);
        var models = (await Body(response))["data"]!.AsArray();
        var ids = models.Select(model => (string?)model!["id"]).ToArray();
        Assert.Contains("lyravox/lyravox-tts-v2/preset-aria", ids);
        Assert.Contains("lyravox/lyravox-tts-calm", ids);
        Assert.Contains("lyravox/lyravox-tts-expressive", ids);
        Assert.DoesNotContain("lyravox/lyravox-tts", ids);
        Assert.DoesNotContain("inferenceapis/gpt-oss-120b", ids);
        Assert.DoesNotContain("inferenceapis/tts-1", ids);
        Assert.Contains(SpeechModel + "/af_heart", ids);
        Assert.Contains("inferenceapis/fixture/other-speech", ids);
        Assert.Equal(0.00000005m, (decimal?)models.Single(model => (string?)model!["id"] == ChatModel)!["pricing"]!["input"]);
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests, request => request.Path == "/v1/models").Headers.Keys);
        Assert.All(host.Requests.Where(request => request.Path.Contains("/voices", StringComparison.Ordinal)), request =>
            Assert.StartsWith("Bearer ", request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Synchronous_speech_uses_native_options_and_charges_only_known_usage()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/audio/speech" => Audio("audio/mpeg"),
            "/v1/audio/speech" when (string?)request.Body!["input"] == "metered" => Charge(Audio("audio/wav"), "0.01", "7"),
            "/v1/audio/speech" when (string?)request.Body!["input"] == "estimated" => Charge(Audio("audio/mpeg"), null, "1000"),
            "/v1/audio/speech" => Audio("audio/mpeg"),
            "/v1/models" => FixtureHost.Json(PublicCatalog),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var lyravox = await host.PostAsync("/api/speech", """
            {"model":"lyravox/lyravox-tts-v2/preset-aria","text":"Hello","language":"en"}
            """, LyravoxKey);
        Assert.Equal(0.00015m, (decimal?)(await Body(lyravox))["providerMetadata"]!["gateway"]!["cost"]);
        var native = Assert.Single(host.Requests, request => request.Path == "/api/v1/audio/speech");
        Assert.Equal("lyravox-tts-v2", (string?)native.Body!["model"]);
        Assert.Equal("preset-aria", (string?)native.Body!["voice"]);
        Assert.Equal("en", (string?)native.Body!["language"]);
        Assert.Null(native.Body!["wait"]);

        using var metered = await host.PostAsync("/api/speech", $$"""
            {"model":"{{SpeechModel}}/af_heart","text":"metered","speed":1.1,"outputFormat":"wav","language":"en"}
            """, InferenceKey);
        var meteredBody = await Body(metered);
        Assert.Equal(0.01m, (decimal?)meteredBody["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(7, (int?)meteredBody["providerMetadata"]!["inferenceapis"]!["usage"]!["input_characters"]);
        var speech = Assert.Single(host.Requests, request => request.Path == "/v1/audio/speech");
        Assert.Equal("hexgrad/Kokoro-82M", (string?)speech.Body!["model"]);
        Assert.Equal("af_heart", (string?)speech.Body!["voice"]);
        Assert.Equal("wav", (string?)speech.Body!["response_format"]);
        Assert.Equal("en", (string?)speech.Body!["language"]);
        AssertNoFinancialHeaders(metered);
        using var estimated = await host.PostAsync("/api/speech", $$"""{"model":"{{SpeechModel}}","text":"estimated"}""", InferenceKey);
        Assert.Equal(0.0048m, (decimal?)(await Body(estimated))["providerMetadata"]!["gateway"]!["cost"]);
        using var unknown = await host.PostAsync("/api/speech", $$"""{"model":"{{SpeechModel}}","text":"unmetered"}""", InferenceKey);
        Assert.Null((await Body(unknown))["providerMetadata"]?["gateway"]?["cost"]);
        using var streaming = await host.PostAsync("/v1/audio/speech", $$"""{"model":"{{SpeechModel}}","input":"test","stream_format":"sse"}""", InferenceKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, streaming.StatusCode);
    }

    [Fact]
    public async Task Compatibility_chat_uses_existing_provider_executed_media_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/audio/speech" => Audio("audio/mpeg"),
            "/v1/models" => FixtureHost.Json(PublicCatalog),
            "/v1/audio/transcriptions" => Charge(FixtureHost.Json("""{"text":"Hello","duration":1.83,"language":"en"}"""), "0.03"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/chat", """
            {"model":"lyravox/lyravox-tts-v2/preset-aria","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"lyravox":{"language":"en"}}}
            """, LyravoxKey);
        var synth = await GatewayTests.Success(speech);
        Assert.Contains("synthesize_speech", synth);
        Assert.Contains("\"providerExecuted\":true", synth);
        Assert.Contains("AQID", synth);
        var native = Assert.Single(host.Requests, request => request.Path == "/api/v1/audio/speech");
        Assert.Equal("en", (string?)native.Body!["language"]);

        using var transcription = await host.PostAsync("/api/chat", """
            {"model":"inferenceapis/whisper-1","messages":[{"id":"u","role":"user","parts":[
              {"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID","filename":"hello.wav"}]}],
             "providerMetadata":{"inferenceapis":{"diarize":true}}}
            """, InferenceKey);
        var transcript = await GatewayTests.Success(transcription);
        Assert.Contains("transcribe_audio", transcript);
        Assert.Contains("\"providerExecuted\":true", transcript);
        Assert.Contains("Hello", transcript);
        Assert.Contains("\"cost\":0.03", transcript);
        var transcribe = Assert.Single(host.Requests, request => request.Path == "/v1/audio/transcriptions");
        Assert.Contains("whisper-1", transcribe.RawBody);
        Assert.Contains("diarize", transcribe.RawBody);
    }

    [Fact]
    public async Task Native_text_preserves_protocol_replay_and_normalizes_cost_from_bodies_and_headers()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(PublicCatalog),
            "/v1/chat/completions" when request.Stream => FixtureHost.Sse(
                """{"id":"ch","object":"chat.completion.chunk","model":"openai/gpt-oss-120b","choices":[{"index":0,"delta":{"reasoning":"Thinking","content":"hello"},"finish_reason":"stop"}]}""",
                $$"""{"id":"ch","object":"chat.completion.chunk","model":"openai/gpt-oss-120b","choices":[],"usage":{{ChatUsage}}}""", "[DONE]"),
            "/v1/responses" => Charge(FixtureHost.Json("""
                {"id":"resp_fixture","object":"response","status":"completed","output":[],"usage":{"input_tokens":6,"output_tokens":2,"total_tokens":8}}
                """), "0.003"),
            "/v1/messages" when request.Stream => FixtureHost.Sse(
                """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","content":[],"usage":{"input_tokens":6,"output_tokens":0}}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3,"cost":0.004}}""",
                """{"type":"message_stop"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"{{ChatModel}}","stream":true,"stream_options":{"include_usage":true},"reasoning_effort":"none",
             "messages":[{"role":"user","content":"hi"}]}
            """, InferenceKey);
        var events = await GatewayTests.Success(chat);
        Assert.Contains("\"cached_tokens\":66", events);
        Assert.Contains("\"reasoning_tokens\":110", events);
        Assert.True(HasStreamCost(events, 0.0025m), events);
        Assert.Equal("none", (string?)Assert.Single(host.Requests, request => request.Path == "/v1/chat/completions").Body!["reasoning_effort"]);

        using var responses = await host.PostAsync("/v1/responses", $$"""
            {"model":"{{ChatModel}}","store":false,"input":[{"role":"user","content":"hi"},
             {"type":"function_call","call_id":"call_fixture","name":"lookup","arguments":"{}"},
             {"type":"function_call_output","call_id":"call_fixture","output":"done"}]}
            """, InferenceKey);
        Assert.Equal(0.003m, (decimal?)(await Body(responses))["metadata"]!["gateway"]!["cost"]);
        AssertNoFinancialHeaders(responses);
        var upstream = Assert.Single(host.Requests, request => request.Path == "/v1/responses").Body!;
        Assert.Null(upstream["store"]);
        Assert.Equal("call_fixture", (string?)upstream["input"]![2]!["call_id"]);
        using var stored = await host.PostAsync("/v1/responses", $$"""{"model":"{{ChatModel}}","previous_response_id":"resp_fixture","input":"next"}""", InferenceKey);
        Assert.False(stored.IsSuccessStatusCode);
        Assert.Single(host.Requests, request => request.Path == "/v1/responses");

        using var messages = await host.PostAsync("/v1/messages", $$"""
            {"model":"{{ChatModel}}","max_tokens":40,"stream":true,"messages":[{"role":"user","content":"hi"}]}
            """, InferenceKey);
        var frames = await GatewayTests.Success(messages);
        Assert.True(HasStreamCost(frames, 0.004m), frames);
    }

    [Fact]
    public async Task Embeddings_reranking_transcription_and_errors_use_existing_routes()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => Charge(FixtureHost.Json("""
                {"model":"BAAI/bge-m3","data":[{"index":0,"embedding":[0.1,0.2]}],"usage":{"prompt_tokens":2,"total_tokens":2,"cost":0}}
                """), "0.1"),
            "/v1/rerank" => Charge(FixtureHost.Json("""
                {"object":"list","results":[{"index":0,"relevance_score":0.978,"document":{"text":"example"}}],"usage":{"total_tokens":251,"cost":0.02}}
                """), "0.1"),
            "/v1/audio/transcriptions" => Charge(FixtureHost.Json("""
                {"language":"en","duration":1.83,"text":"Hello","words":[{"word":"Hello","start":0.06,"end":0.26,"speaker":"SPEAKER_00"}]}
                """), "0.03"),
            "/v1/models" => FixtureHost.Json(PublicCatalog),
            "/v1/chat/completions" => Busy(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embeds = await host.PostAsync("/api/embeddings", """{"model":"inferenceapis/BAAI/bge-m3","values":["hello"],"dimensions":2}""", InferenceKey);
        var embedding = await Body(embeds);
        Assert.Equal(0m, (decimal?)embedding["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(2, (int?)embedding["usage"]!["tokens"]);
        Assert.Null(embedding["response"]!["headers"]?["X-Cost-USD"]);
        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"inferenceapis/Qwen/Qwen3-Reranker-8B","query":"hello","topN":1,"documents":{"type":"text","values":[{"text":"example"}]},
             "providerOptions":{"inferenceapis":{"return_documents":true}}}
            """, InferenceKey);
        var ranked = await Body(rerank);
        Assert.Equal(0.02m, (decimal?)ranked["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(251, (int?)ranked["response"]!["body"]!["usage"]!["total_tokens"]);
        Assert.True((bool?)Assert.Single(host.Requests, request => request.Path == "/v1/rerank").Body!["return_documents"]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(TranscriptModel), "model");
        form.Add(Audio("audio/wav").Content, "file", "hello.wav");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        form.Add(new StringContent("true"), "diarize");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, InferenceKey);
        Assert.Equal("SPEAKER_00", (string?)(await Body(transcript))["words"]![0]!["speaker"]);
        AssertNoFinancialHeaders(transcript);
        var native = Assert.Single(host.Requests, request => request.Path == "/v1/audio/transcriptions");
        Assert.Contains("timestamp_granularities[]", native.RawBody);
        Assert.Contains("verbose_json", native.RawBody);

        using var busy = await host.PostAsync("/v1/chat/completions", $$"""{"model":"{{ChatModel}}","messages":[{"role":"user","content":"hi"}]}""", InferenceKey);
        Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(9), busy.Headers.RetryAfter?.Delta);
        Assert.Contains("upstream_rate_limited", await busy.Content.ReadAsStringAsync());
        AssertNoFinancialHeaders(busy);
    }

    private static readonly (string, string) LyravoxKey = ("X-lyravox-Key", "lvx_fixture");
    private static readonly (string, string) InferenceKey = ("X-inferenceapis-Key", "inference-fixture");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddLyravox().AddInferenceAPIs(), additionalHttpClients: ["lyravox", "inferenceapis"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static bool HasStreamCost(string events, decimal cost) => events.Split('\n')
        .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..]))
        .Any(frame => (decimal?)frame?["metadata"]?["gateway"]?["cost"] == cost);
    private static HttpResponseMessage Audio(string type) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } } };
    private static HttpResponseMessage Charge(HttpResponseMessage response, string? cost, string? characters = null)
    {
        if (cost is not null) response.Headers.Add("X-Cost-USD", cost);
        if (characters is not null) response.Headers.Add("X-Usage-Characters", characters);
        response.Headers.Add("X-Balance-Remaining", "29.9");
        response.Headers.Add("X-Key-Spend-Remaining", "8.0");
        return response;
    }
    private static HttpResponseMessage Busy()
    {
        var response = Charge(FixtureHost.Json("""{"error":{"message":"Backend is busy.","code":"upstream_rate_limited","type":"rate_limit_error"}}""", HttpStatusCode.TooManyRequests), null);
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(9));
        return response;
    }
    private static void AssertNoFinancialHeaders(HttpResponseMessage response)
    {
        Assert.False(response.Headers.Contains("X-Cost-USD"));
        Assert.False(response.Headers.Contains("X-Usage-Characters"));
        Assert.False(response.Headers.Contains("X-Balance-Remaining"));
        Assert.False(response.Headers.Contains("X-Key-Spend-Remaining"));
    }
}
