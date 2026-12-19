using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Hoppou;
using Streaik.Providers.NeuronAI;

namespace Streaik.Gateway.Tests;

public sealed class HoppouNeuronAITests
{
    private static readonly (string Name, string Value) Hoppou = ("x-hoppouai-key", "h_ai_fixture_secret");
    private static readonly (string Name, string Value) Neuron = ("x-neuronai-key", "neuron_fixture_secret");
    private const string ChatModel = "account-model";

    [Fact]
    public async Task Discovery_uses_account_scoped_voices_and_language_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/tts/v1/voices/available" => FixtureHost.Json("""{"voices":[{"voice_id":"alba","name":"Alba","type":"builtin"},{"voice_id":"shared","name":"Custom","type":"custom"}]}"""),
            "/api/v1/tts/voices" => FixtureHost.Json("""{"data":[{"id":"kamron","name":"Kamron","type":"stock"}],"next_cursor":"a+b /?"}"""),
            "/api/v1/tts/voices?cursor=a%2Bb%20%2F%3F" => FixtureHost.Json("""{"data":[{"id":"custom-id","name":"Private","type":"custom"}],"next_cursor":null}"""),
            "/api/v1/models" => FixtureHost.Json($$"""{"object":"list","data":[{"id":"{{ChatModel}}","object":"model","owned_by":"neuronai","created":0}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Hoppou, Neuron);
        var models = (await Read(response))["data"]!.AsArray().Where(model => model is not null)
            .ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Equal("speech", models["hoppouai/pocket-tts/alba"]);
        Assert.Equal("speech", models["hoppouai/pocket-tts/shared"]);
        Assert.Equal("speech", models["hoppouai/omnivoice/shared"]);
        Assert.DoesNotContain("hoppouai/omnivoice/alba", models.Keys);
        Assert.Equal("transcription", models["hoppouai/parakeet"]);
        Assert.Equal("speech", models["neuronai/tts/kamron"]);
        Assert.Equal("speech", models["neuronai/tts/custom-id"]);
        Assert.Equal("transcription", models["neuronai/stt"]);
        Assert.Equal("language", models[$"neuronai/{ChatModel}"]);
        Assert.Equal("embedding", models["neuronai/bge-m3"]);
        Assert.Equal("reranking", models["neuronai/bge-reranker-v2-m3"]);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Hoppou_uses_native_speech_download_and_chunked_endpoints()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/tts/v1/audio/speech" => Audio("audio/mpeg"),
            "/tts/v1/audio/speech/stream" => Audio("application/octet-stream"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"hoppouai/omnivoice/clone","input":"Hello","language":"ja","response_format":"mp3","speed":1.1}""", Hoppou);
        speech.EnsureSuccessStatusCode();
        Assert.Equal("speech.mp3", speech.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("omnivoice", (string?)sent["model"]);
        Assert.Equal("clone", (string?)sent["voice"]);
        Assert.Equal("ja", (string?)sent["language"]);
        Assert.Equal(1.1, (double?)sent["speed"]);

        using var streamed = await host.PostAsync("/api/speech/stream", """{"model":"hoppouai/pocket-tts/alba","text":[{"type":"text","text":"Hello"}]}""", Hoppou);
        streamed.EnsureSuccessStatusCode();
        var frames = await streamed.Content.ReadAsStringAsync();
        Assert.Contains("AQID", frames);
        Assert.Contains("pcm", frames);
        Assert.Equal("pocket-tts", (string?)host.Requests.Last().Body!["model"]);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);
    }

    [Fact]
    public async Task Hoppou_transcription_keeps_subtitles_and_verbose_metadata()
    {
        const string subtitle = "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nHello\n";
        await using var host = await Start(request =>
        {
            Assert.Equal("/tts/v1/audio/transcriptions", request.Path);
            return request.RawBody!.Contains("\r\nvtt\r\n", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK) { Content = new StringContent(subtitle, Encoding.UTF8, "text/vtt") }
                : FixtureHost.Json("""{"text":"Hello","duration":1.5,"language":"en","processing_time":0.02,"segments":[{"start":0,"end":1.5,"text":"Hello","confidence":0.97}]}""");
        });
        using var raw = await host.PostFormAsync("/v1/audio/transcriptions", Upload("hoppouai/whisper-1", ("response_format", "vtt")), Hoppou);
        Assert.Equal("text/vtt", raw.Content.Headers.ContentType?.MediaType);
        Assert.Equal(subtitle, await raw.Content.ReadAsStringAsync());
        Assert.Contains("\r\nwhisper-1\r\n", Assert.Single(host.Requests).RawBody!);

        using var standard = await host.PostAsync("/api/transcriptions", """{"model":"hoppouai/parakeet","audio":"AQID","mediaType":"audio/wav"}""", Hoppou);
        var transcript = await Read(standard);
        Assert.Equal("Hello", (string?)transcript["text"]);
        Assert.Equal(0.97, (double?)transcript["providerMetadata"]!["hoppouai"]!["segments"]![0]!["confidence"]);
    }

    [Fact]
    public async Task Neuron_speech_and_transcription_preserve_native_fields_and_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("turn-id", request.Headers["Idempotency-Key"]);
            var response = request.Path switch
            {
                "/api/v1/tts/synthesize" => Audio("audio/ogg"),
                "/api/v1/stt/transcribe" => FixtureHost.Json("""{"data":{"text":"Salom","language":"uz","duration_seconds":1.5,"segments":[{"start":0,"end":1.5,"text":"Salom"}],"cost":1.5,"balance":50},"request_id":"stt-1"}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
            response.Headers.Add("X-Cost", "1.5");
            response.Headers.Add("Idempotency-Replayed", "1");
            response.Headers.Add("Set-Cookie", "private=do-not-forward");
            response.Headers.Add("X-Request-Id", Neuron.Value); // A misbehaving upstream must not echo credentials in headers.
            return response;
        });
        var idem = ("Idempotency-Key", "turn-id");
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"neuronai/tts/kamron","text":"Salom","format":"opus","quality":"high","speed":0.9}""", Neuron, idem);
        speech.EnsureSuccessStatusCode();
        Assert.Equal("audio/ogg", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal("1.5", Assert.Single(speech.Headers.GetValues("X-Cost")));
        Assert.False(speech.Headers.Contains("Set-Cookie"));
        Assert.False(speech.Headers.Contains("X-Request-Id"));
        var payload = Assert.Single(host.Requests).Body!;
        Assert.Equal("kamron", (string?)payload["voice_id"]);
        Assert.Equal("high", (string?)payload["quality"]);
        Assert.Equal("Salom", (string?)payload["text"]);
        Assert.Null(payload["model"]);
        Assert.Null(payload["input"]);

        using var stt = await host.PostFormAsync("/v1/audio/transcriptions", Upload("neuronai/stt", ("language", "uz")), Neuron, idem);
        Assert.Equal("1", Assert.Single(stt.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal("stt-1", (string?)(await Read(stt))["request_id"]);
        var multipart = host.Requests.Last().RawBody!;
        Assert.Contains("\r\nuz\r\n", multipart);
        Assert.DoesNotContain("name=model", multipart);

        using var normalized = await host.PostAsync("/api/transcriptions", """{"model":"neuronai/stt","audio":"AQID","mediaType":"audio/wav"}""", Neuron, idem);
        var transcript = await Read(normalized);
        Assert.Equal("Salom", (string?)transcript["text"]);
        Assert.Equal(1.5, (double?)transcript["providerMetadata"]!["neuronai"]!["data"]!["cost"]);
        Assert.Contains("\r\nauto\r\n", host.Requests.Last().RawBody!);
    }

    [Fact]
    public async Task Neuron_chat_streams_and_accepts_tool_replay_without_server_state()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/chat/completions", request.Path);
            Assert.Equal(ChatModel, (string?)request.Body!["model"]);
            Assert.Null(request.Body["store"]);
            if (request.Stream) return FixtureHost.Sse(
                """{"id":"turn","object":"chat.completion.chunk","created":0,"model":"account-model","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":null}]}""",
                """{"id":"turn","object":"chat.completion.chunk","created":0,"model":"account-model","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}""", "[DONE]");
            return FixtureHost.Json("""{"id":"next-turn","object":"chat.completion","created":0,"model":"account-model","choices":[{"index":0,"message":{"role":"assistant","content":"Salom"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}""");
        });
        using var stream = await host.PostAsync("/v1/chat/completions", """{"model":"neuronai/account-model","stream":true,"stop":"  ","messages":[{"role":"user","content":"Check"}],"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],"neuronai":{"parallel_tool_calls":false}}""", Neuron);
        stream.EnsureSuccessStatusCode();
        Assert.Contains("call-1", await stream.Content.ReadAsStringAsync());
        var first = Assert.Single(host.Requests).Body!;
        Assert.Equal("  ", (string?)first["stop"]);
        Assert.Equal(false, (bool?)first["parallel_tool_calls"]);
        using var replay = await host.PostAsync("/v1/chat/completions", """{"model":"neuronai/account-model","messages":[{"role":"user","content":"Check"},{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},{"role":"tool","tool_call_id":"call-1","content":"42"}]}""", Neuron);
        Assert.Equal("Salom", (string?)(await Read(replay))["choices"]![0]!["message"]!["content"]);
        var messages = host.Requests.Last().Body!["messages"]!;
        Assert.Equal("call-1", (string?)messages[1]!["tool_calls"]![0]!["id"]);
        Assert.Equal("call-1", (string?)messages[2]!["tool_call_id"]);
    }

    [Fact]
    public async Task Neuron_embeddings_and_rerank_preserve_native_usage_and_options()
    {
        await using var host = await Start(request =>
        {
            var response = request.Path switch
            {
                "/api/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"bge-m3","data":[{"object":"embedding","index":0,"embedding":[0.125]}],"usage":{"prompt_tokens":4,"total_tokens":4}}"""),
                "/api/v1/rerank" => FixtureHost.Json("""{"id":"rank-1","model":"bge-reranker-v2-m3","results":[{"index":1,"relevance_score":0.9,"document":{"text":"match"}}],"meta":{"billed_units":{"input_tokens":8}},"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
            response.Headers.Add("X-Cost", "0.01");
            return response;
        });
        using var embed = await host.PostAsync("/api/embeddings", """{"model":"neuronai/bge-m3","values":["text"]}""", Neuron);
        var vectors = await Read(embed);
        Assert.Equal(0.125, (double?)vectors["embeddings"]![0]![0]);
        Assert.Equal("0.01", (string?)vectors["response"]!["headers"]!["X-Cost"]);
        Assert.Equal("float", (string?)Assert.Single(host.Requests).Body!["encoding_format"]);

        using var rerank = await host.PostAsync("/api/rerank", """{"model":"neuronai/bge-reranker-v2-m3","query":"weather","documents":{"type":"text","values":["other","match"]},"topN":1,"providerOptions":{"neuronai":{"return_documents":true}}}""", Neuron);
        var result = await Read(rerank);
        Assert.Equal(1, (int?)result["ranking"]![0]!["index"]);
        Assert.Equal("match", (string?)result["providerMetadata"]!["neuronai"]!["results"]![0]!["document"]!["text"]);
        Assert.Equal(true, (bool?)host.Requests.Last().Body!["return_documents"]);
        Assert.Equal(1, (int?)host.Requests.Last().Body!["top_n"]);
    }

    [Fact]
    public async Task Chat_media_uses_existing_provider_executed_MCP_results()
    {
        await using var host = await Start(request => request.Path == "/tts/v1/audio/speech" ? Audio("audio/mpeg")
            : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync("/api/chat", """{"model":"hoppouai/pocket-tts/alba","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""", Hoppou);
        response.EnsureSuccessStatusCode();
        var stream = await response.Content.ReadAsStringAsync();
        Assert.Contains("synthesize_speech", stream);
        Assert.Contains("tool-output-available", stream);
        Assert.Contains("providerExecuted", stream);
        Assert.Contains("AQID", stream);
    }

    [Fact]
    public async Task Native_upstream_errors_keep_status_and_retry_after_without_leaking_keys()
    {
        await using var host = await Start(request =>
        {
            var response = FixtureHost.Json($$$"""{"error":{"code":"rate_limit_exceeded","message":"Wait before retrying {{{request.Headers["Authorization"]}}}"}}""", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return response;
        });
        using var rejected = await host.PostAsync("/v1/audio/speech", """{"model":"hoppouai/pocket-tts/alba","input":"Hi"}""", Hoppou);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), rejected.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain(Hoppou.Value, await rejected.Content.ReadAsStringAsync());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(request =>
        {
            var expected = request.Host switch
            {
                "api.hoppou.ai" => Hoppou.Value,
                "my.neuronai.uz" => Neuron.Value,
                _ => throw new InvalidOperationException(request.Host)
            };
            Assert.Equal("Bearer " + expected, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Hoppou.Name));
            Assert.False(request.Headers.ContainsKey(Neuron.Name));
            return handler(request);
        }, configure: services => services.AddHoppouAI().AddNeuronAI(), additionalHttpClients: ["hoppouai", "neuronai"]);

    private static HttpResponseMessage Audio(string type)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(type);
        response.Content.Headers.ContentDisposition = new("attachment") { FileName = "speech.mp3" };
        return response;
    }

    private static MultipartFormDataContent Upload(string model, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        return form;
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonNode.Parse(body)!;
    }
}
