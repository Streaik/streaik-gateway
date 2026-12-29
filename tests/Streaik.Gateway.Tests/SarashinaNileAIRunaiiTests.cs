using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SarashinaNileAIRunaiiTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";
    private const string Thinking = "sarashina/sarashina3.2v-nano-thinking";
    private const string Opaque = "Y2lwaGVydGV4dA==";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Models_use_authenticated_catalogs_respect_readiness_and_keep_empty_lists(bool empty)
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.sarashina.ai" => FixtureHost.Json("""{"data":[{"id":"sarashina3.2-tts"},{"id":"sarashina3.2-asr"},{"id":"sarashina3.2v-embedding"},{"id":"sarashina3-rerank"}]}"""),
            "api.nileai.com" => FixtureHost.Json(empty ? """{"data":[]}""" : """{"data":[{"id":"nile-amharic-8b","owned_by":"nileai"}]}"""),
            "api.runaii.cloud" => FixtureHost.Json(empty ? """{"data":[]}""" : """{"data":[{"id":"deepseek-v4-flash","is_ready":true},{"id":"unavailable","is_ready":false}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("sarashina"), Key("nileai"), Key("runaii"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(!empty, models.ContainsKey("nileai/nile-amharic-8b"));
        Assert.Equal(!empty, models.ContainsKey("runaii/deepseek-v4-flash"));
        Assert.DoesNotContain("runaii/unavailable", models.Keys);
        Assert.Equal("translate", (string?)models["sarashina/sarashina3.2-translate"]!["tags"]![0]);
        Assert.Equal("speech", (string?)models["sarashina/sarashina3.2-tts"]!["type"]);
        Assert.Equal("transcription", (string?)models["sarashina/sarashina3.2-asr"]!["type"]);
        Assert.Equal("embedding", (string?)models["sarashina/sarashina3.2v-embedding"]!["type"]);
        Assert.Equal("reranking", (string?)models["sarashina/sarashina3-rerank"]!["type"]);
        var sent = host.Requests.ToDictionary(request => request.Host);
        Check(sent["api.sarashina.ai"], "/v1/models", "sarashina");
        Check(sent["api.nileai.com"], "/v1/models", "nileai");
        Check(sent["api.runaii.cloud"], "/api/v1/models", "runaii");
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(WebChat, true)]
    public async Task NileAI_routes_chat_and_keeps_usage(string route, bool stream)
    {
        await using var host = await Start(sent => sent.Stream ? FixtureHost.Sse(
            """{"id":"chat1","model":"nile-amharic-8b","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"chat1","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chat1","model":"nile-amharic-8b","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}"""));
        var request = GatewayTests.Request(route, "nileai/nile-amharic-8b", stream);
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("nileai"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(route == WebChat ? "totalTokens" : "total_tokens", wire);
        var upstream = Assert.Single(host.Requests, sent => sent.Method == "POST");
        Check(upstream, Chat, "nileai");
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("nile-amharic-8b", (string?)upstream.Body!["model"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Runaii_uses_native_dialects_and_preserves_reported_cost(string route)
    {
        await using var host = await Start(sent => sent.Path switch
        {
            Chat => FixtureHost.Json("""{"id":"chat1","model":"deepseek-v4-flash","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cost":0.000006}}"""),
            Responses => FixtureHost.Json("""{"id":"resp_1","model":"deepseek-v4-flash","status":"completed","created_at":1,"output":[],"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11,"cost":0.000006}}"""),
            "/api/v1/messages" => FixtureHost.Json("""{"type":"message","id":"msg_1","model":"deepseek-v4-flash","role":"assistant","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":8,"output_tokens":3}}"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        var request = GatewayTests.Request(route, "runaii/deepseek-v4-flash", false);
        if (route == Messages) request["top_k"] = 12;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("runaii"), GatewayTests.AnthropicVersion);
        var result = await Body(response);
        var upstream = Assert.Single(host.Requests, sent => sent.Method == "POST");
        Assert.Equal("deepseek-v4-flash", (string?)upstream.Body!["model"]);
        if (route == Messages)
        {
            Assert.Equal("/api/v1/messages", upstream.Path);
            Assert.Equal("fixture-runaii", upstream.Headers["x-api-key"]);
            Assert.Equal(GatewayTests.AnthropicVersion.Item2, upstream.Headers["anthropic-version"]);
            Assert.False(upstream.Headers.ContainsKey("Authorization"));
            Assert.Equal(12, (int?)upstream.Body["top_k"]);
        }
        else
        {
            Check(upstream, route, "runaii");
            Assert.Equal(0.000006m, (decimal?)result["usage"]!["cost"]);
        }
    }

    [Theory]
    [InlineData(Responses, "response.completed")]
    [InlineData(Messages, "message_stop")]
    public async Task Runaii_streams_native_events(string route, string terminal)
    {
        await using var host = await Start(sent => sent.Path == Responses ? FixtureHost.Reply(sent) : FixtureHost.Sse(
            FixtureHost.MessageStart, FixtureHost.MessageDelta, FixtureHost.MessageStop));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "runaii/deepseek-v4-flash", true).ToJsonString(), Key("runaii"));
        Assert.Contains(terminal, await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.True(sent.Stream);
        if (route == Messages)
        {
            Assert.Equal("/api/v1/messages", sent.Path);
            Assert.Equal("fixture-runaii", sent.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        }
        else Check(sent, Responses, "runaii");
    }

    [Fact]
    public async Task Sarashina_replays_opaque_reasoning_without_displaying_it_as_thought_text()
    {
        await using var host = await Start(sent => sent.Stream ? FixtureHost.Sse(
            """{"id":"turn","model":"sarashina3.2v-nano-thinking","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"}}]}""",
            $$"""{"id":"turn","choices":[{"index":0,"delta":{"reasoning":"{{Opaque}}"},"finish_reason":"stop"}]}""",
            """{"id":"turn","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":9,"total_tokens":13}}""", "[DONE]")
            : FixtureHost.Json($$"""{"id":"turn","model":"sarashina3.2v-nano-thinking","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello","reasoning":"{{Opaque}}"},"finish_reason":"stop"}]}"""));
        var request = GatewayTests.Request(WebChat, Thinking, true);
        using var response = await host.PostAsync(WebChat, request.ToJsonString(), Key("sarashina"));
        var wire = await GatewayTests.Success(response);
        Assert.DoesNotContain("reasoning-delta", wire);
        var reasoning = GatewayTests.Part(wire, "reasoning-end")["providerMetadata"];
        Assert.Contains(Opaque, reasoning!.ToJsonString());
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = reasoning.DeepClone() },
            new JsonObject { ["type"] = "text", ["text"] = "hello" }) });
        using var replayed = await host.PostAsync(WebChat, request.ToJsonString(), Key("sarashina"));
        await GatewayTests.Success(replayed);
        Assert.Equal(Opaque, (string?)host.Requests.Last(sent => sent.Path == Chat).Body!["messages"]![1]!["reasoning"]);

        using var translated = await host.PostAsync(Responses, $$"""{"model":"{{Thinking}}","input":"test","include":["reasoning.encrypted_content"]}""", Key("sarashina"));
        var result = await Body(translated);
        var item = Assert.Single(result["output"]!.AsArray(), item => item?["type"]?.GetValue<string>() == "reasoning");
        Assert.Equal(Opaque, (string?)item!["encrypted_content"]);
    }

    [Fact]
    public async Task Sarashina_translates_and_routes_native_embedding_and_rerank_options()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/translate" => FixtureHost.Json("""{"translated_text":"こんにちは"}"""),
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[1.0,0.2]}],"usage":{"prompt_tokens":9,"total_tokens":9}}"""),
            "/v1/rerank" => FixtureHost.Json("""{"data":[{"result":[{"document_id":1,"score":0.9},{"document_id":0,"score":0.4}]}],"usage":{"prompt_tokens":10,"completion_tokens":0,"total_tokens":10}}"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        var key = Key("sarashina");
        using var translation = await host.PostAsync(Chat, """
            {"model":"sarashina/sarashina3.2-translate","messages":[{"role":"user","content":"Hello"}],
             "sarashina":{"source_lang":"en","target_lang":"ja","style":"polite"}}
            """, key);
        Assert.Equal("こんにちは", (string?)(await Body(translation))["choices"]![0]!["message"]!["content"]);
        var translated = Assert.Single(host.Requests, sent => sent.Path == "/v1/translate").Body!;
        Assert.Equal("Hello", (string?)translated["text"]);
        Assert.Equal("polite", (string?)translated["style"]);
        Assert.False(translated.AsObject().ContainsKey("model"));

        using var embedding = await host.PostAsync("/v1/embeddings", """
            {"model":"sarashina/sarashina3.2v-embedding","task_type":"RETRIEVAL_DOCUMENT",
             "input":{"content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}}
            """, key);
        Assert.Equal(9, (int?)(await Body(embedding))["usage"]!["total_tokens"]);
        var embedded = Assert.Single(host.Requests, sent => sent.Path == "/v1/embeddings").Body!;
        Assert.Equal("RETRIEVAL_DOCUMENT", (string?)embedded["task_type"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)embedded["input"]!["content"]![0]!["image_url"]!["url"]);

        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"sarashina/sarashina3-rerank","query":"example","documents":{"type":"text","values":["a","b"]},
             "topN":1,"providerOptions":{"sarashina":{"task_type":"CUSTOMIZE","query_instruction":"Find examples."}}}
            """, key);
        var ranked = await Body(rerank);
        Assert.Equal(1, (int?)Assert.Single(ranked["ranking"]!.AsArray())!["index"]);
        Assert.Equal(10, (int?)ranked["response"]!["body"]!["usage"]!["total_tokens"]);
        var upstream = Assert.Single(host.Requests, sent => sent.Path == "/v1/rerank");
        Check(upstream, "/v1/rerank", "sarashina");
        Assert.Equal("Find examples.", (string?)upstream.Body!["query_instruction"]);
        Assert.Null(upstream.Body["top_n"]);
    }

    [Fact]
    public async Task Sarashina_preserves_batch_transcription_headers_and_speech_stream_usage()
    {
        await using var host = await Start(sent =>
        {
            if (sent.Path == "/v1/audio/speech" && sent.Stream)
                return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","response_format":"wav"}""",
                    """{"type":"speech.audio.done","usage":{"input_tokens":6,"output_tokens":453,"total_tokens":459,"input_token_details":{"text_tokens":6,"audio_tokens":0}}}""");
            if (sent.Path == "/v1/audio/speech")
            {
                var content = new ByteArrayContent([1, 2, 3]);
                content.Headers.ContentType = new(sent.Body?["stream_format"]?.GetValue<string>() == "audio" ? "audio/pcm" : "audio/wav");
                return new() { Content = content };
            }
            var response = new HttpResponseMessage { Content = new StringContent("こんにちは", Encoding.UTF8, "text/plain") };
            response.Headers.Add("X-ASR-Model-Fingerprint", "model-revision");
            return response;
        });
        var key = Key("sarashina");
        using var form = new MultipartFormDataContent();
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "clip.wav");
        form.Add(new StringContent("sarashina/sarashina3.2-asr"), "model");
        form.Add(new StringContent("text"), "response_format");
        form.Add(new StringContent("""["Sarashina"]"""), "keywords");
        using var asr = await host.PostFormAsync("/v1/audio/transcriptions", form, key);
        Assert.Equal("こんにちは", await GatewayTests.Success(asr));
        Assert.Equal("model-revision", Assert.Single(asr.Headers.GetValues("X-ASR-Model-Fingerprint")));
        var transcribed = Assert.Single(host.Requests);
        Check(transcribed, "/v1/audio/transcriptions", "sarashina");
        Assert.Contains("""["Sarashina"]""", transcribed.RawBody);

        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"sarashina/sarashina3.2-tts","input":"こんにちは","voice":"ja_f_1","stream_format":"sse","seed":42}
            """, key);
        var wire = await GatewayTests.Success(speech);
        Assert.Contains("event: speech.audio.done", wire);
        Assert.Contains("\"response_format\":\"wav\"", wire);
        Assert.Contains("\"total_tokens\":459", wire);
        Assert.Contains("\"input_token_details\"", wire);
        var synthesized = Assert.Single(host.Requests, sent => sent.Path == "/v1/audio/speech");
        Assert.Equal("sse", (string?)synthesized.Body!["stream_format"]);
        Assert.Equal(42, (int?)synthesized.Body["seed"]);

        using var raw = await host.PostAsync("/v1/audio/speech", """
            {"model":"sarashina/sarashina3.2-tts","input":"こんにちは","voice":"ja_f_1","stream_format":"audio","response_format":"pcm"}
            """, key);
        raw.EnsureSuccessStatusCode();
        Assert.Equal("audio/pcm", raw.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await raw.Content.ReadAsByteArrayAsync());

        using var sdk = await host.PostAsync("/api/speech/stream", """
            {"model":"sarashina/sarashina3.2-tts","text":[{"type":"text","text":"こんにちは"}],"voice":"ja_f_1"}
            """, key);
        var sdkWire = await GatewayTests.Success(sdk);
        Assert.Contains("\"inputTokens\":6", sdkWire);
        Assert.Contains("\"outputTokens\":453", sdkWire);

        using var speechChat = await host.PostAsync(WebChat, """
            {"model":"sarashina/sarashina3.2-tts","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"こんにちは"}]}],
             "providerMetadata":{"sarashina":{"voice":"ja_m_1"}}}
            """, key);
        var chatWire = await GatewayTests.Success(speechChat);
        Assert.Contains("synthesize_speech", chatWire);
        Assert.Contains("AQID", chatWire);
        Assert.Equal("ja_m_1", (string?)host.Requests.Last(sent => sent.Path == "/v1/audio/speech").Body!["voice"]);
    }

    private static void Check(FixtureHost.UpstreamRequest request, string path, string provider)
    {
        Assert.Equal(path, request.Path);
        Assert.Equal($"Bearer fixture-{provider}", request.Headers["Authorization"]);
    }

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddSarashina().AddNileAI().AddRunaii(),
            additionalHttpClients: ["sarashina", "nileai", "runaii"]);
}
