using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class AmanaiMansaTests
{
    private static readonly (string, string) Amanai = ("X-Amanai-Key", "amanai-fixture-key");
    private static readonly (string, string) Mansa = ("X-Mansa-Key", "mansa-fixture-key");
    private const string Prefix = "amanai/amanai/";
    private const string MansaTurn = """
        {"model":"mansa/mansa-ai","messages":[{"role":"system","content":"Keep it brief."},{"role":"user","content":"Tell me about Accra."},{"role":"assistant","content":"Accra is in Ghana."},{"role":"user","content":"What is its population?"}]}
        """;
    private const string MansaReply = """
        {"context":"ok","data":{"id":"mansa-turn","message":"Hello from Accra","sources":["https://example.test/accra"]},"meta":{"model":"mansa-ai","finishReason":"stop","usage":{"promptTokens":11,"completionTokens":4,"totalTokens":15}}}
        """;

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"Hi"}],"thinking":"medium"}""")]
    [InlineData("/v1/responses", """{"input":"Hi","reasoning":{"effort":"medium"}}""")]
    [InlineData("/v1/messages", """{"max_tokens":100,"messages":[{"role":"user","content":"Hi"}],"providerOptions":{"amanai":{"thinking":"medium"}}}""")]
    public async Task AmanaiPreservesNativeModelAndOptions(string path, string body)
    {
        await using var host = await Start(Reply);
        var request = JsonNode.Parse(body)!;
        request["model"] = Prefix + "glm-5.3";
        using var response = await host.PostAsync(path, request.ToJsonString(), Amanai, Mansa);
        Assert.Contains("future_response", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.amanai.sh", sent.Host);
        Assert.Equal(path, sent.Path);
        Assert.Equal("amanai/glm-5.3", (string?)sent.Body!["model"]);
        Assert.Equal("medium", (string?)(path == "/v1/responses" ? sent.Body["reasoning"]?["effort"] : sent.Body["thinking"]));
        Assert.Equal("Bearer " + Amanai.Item2, sent.Headers["Authorization"]);
        Assert.DoesNotContain(Mansa.Item2, string.Join(' ', sent.Headers.Values));
    }

    [Fact]
    public async Task AmanaiDiscoversTypedModelsWithoutEnablingRealtime()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/models" => Json("""{"data":[{"id":"amanai/glm-5.3","context_length":1000000,"max_output":128000},{"id":"amanai/grok-voice-transcribe-2.0"},{"id":"amanai/grok-voice-tts"},{"id":"amanai/gpt-live"},{"id":"amanai/grok-voice-3.0"},{"id":"amanai/jev-1.13","modality":"structured_evaluation"}]}"""),
            "/v1/models?type=embedding" => Json("""{"data":[{"id":"amanai/bge-m3"}]}"""),
            "/v1/models?type=rerank" => Json("""{"data":[{"id":"amanai/bge-reranker-base"}]}"""),
            _ => throw new InvalidOperationException(req.Path)
        });
        using var response = await host.GetAsync("/v1/models", Amanai, Mansa);
        var rows = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Contains(rows, item => (string?)item?["id"] == Prefix + "glm-5.3" && (string?)item?["type"] == "language");
        foreach (var (id, type) in new[] { ("grok-voice-transcribe-2.0", "transcription"), ("grok-voice-tts", "speech"), ("bge-m3", "embedding"), ("bge-reranker-base", "reranking") })
            Assert.Contains(rows, item => (string?)item?["id"] == Prefix + id && (string?)item?["type"] == type && item?["tags"] is null);
        Assert.Contains(rows, item => (string?)item?["id"] == "mansa/mansa-ai");
        Assert.DoesNotContain(rows, item => (string?)item?["id"] is Prefix + "gpt-live" or Prefix + "grok-voice-3.0" or Prefix + "jev-1.13");
        Assert.All(host.Requests, sent => Assert.Equal("Bearer " + Amanai.Item2, sent.Headers["Authorization"]));
        using var token = await host.PostAsync($"/api/realtime/token/{Prefix}grok-voice-transcribe-2.0", "{}", Amanai);
        Assert.False(token.IsSuccessStatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task AmanaiMediaAndRetrievalKeepNativeFields()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/images/generations" => Json("""{"created":1,"output_format":"png","data":[{"b64_json":"AQID"}]}"""),
            "/v1/audio/transcriptions" => Json("""{"text":"Amanai transcript","segments":[],"custom_audio_metadata":true}"""),
            "/v1/embeddings" => Json("""{"object":"list","model":"amanai/bge-m3","data":[{"object":"embedding","index":0,"embedding":[0.25,0.5]}],"usage":{"item_count":1,"dimensions":2}}"""),
            "/v1/rerank" => Json("""{"object":"list","model":"amanai/bge-reranker-base","results":[{"index":1,"relevance_score":0.75}]}"""),
            _ => throw new InvalidOperationException(req.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"amanai/amanai/grok-imagine-image-2.0","prompt":"A scenic lake","aspect_ratio":"3:2","resolution":"2k"}
            """, Amanai, ("Idempotency-Key", "image-fixture"));
        Assert.Contains("AQID", await GatewayTests.Success(image));
        using var upload = new MultipartFormDataContent { { new StringContent(Prefix + "grok-voice-transcribe-2.0"), "model" },
            { new StringContent("diarized_json"), "response_format" },
            { new ByteArrayContent([82, 73, 70, 70]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav" } };
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", upload, Amanai);
        Assert.Contains("custom_audio_metadata", await GatewayTests.Success(transcript));
        using var vectors = await host.PostAsync("/v1/embeddings", """
            {"model":"amanai/amanai/bge-m3","input":["test"],"encoding_format":"float"}
            """, Amanai);
        Assert.Contains("0.25", await GatewayTests.Success(vectors));
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"amanai/amanai/bge-reranker-base","query":"language","documents":{"type":"text","values":["one","two"]},"topN":1}
            """, Amanai);
        Assert.Contains("0.75", await GatewayTests.Success(rank));
        Assert.Collection(host.Requests, generated =>
        {
            Assert.Equal("2k", (string?)generated.Body!["resolution"]);
            Assert.Equal("image-fixture", generated.Headers["Idempotency-Key"]);
        }, transcribed =>
        {
            Assert.Contains("diarized_json", transcribed.RawBody);
            Assert.Contains("amanai/grok-voice-transcribe-2.0", transcribed.RawBody);
        }, embedded => Assert.Equal("amanai/bge-m3", (string?)embedded.Body!["model"]),
            reranked => Assert.Equal(1, (int?)reranked.Body!["top_n"]));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"type\":\"web_search\"}]")]
    [InlineData("[{\"type\":\"web_fetch\"}]")]
    [InlineData("\"auto\"")]
    public async Task MansaPreservesStatelessHistoryAndNativeToolSelection(string tools)
    {
        await using var host = await Start(_ => Json(MansaReply));
        var body = JsonNode.Parse(MansaTurn)!;
        body["providerOptions"] = new JsonObject { ["mansa"] = new JsonObject { ["tools"] = JsonNode.Parse(tools), ["response_language"] = "english" } };
        using var response = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Mansa, Amanai);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("https://example.test/accra", wire);
        Assert.Contains("total_tokens", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.mymansa.ai", sent.Host);
        Assert.Equal("/v1/chat", sent.Path);
        Assert.Equal("Bearer " + Mansa.Item2, sent.Headers["Authorization"]);
        Assert.Equal("What is its population?", (string?)sent.Body!["message"]);
        Assert.Equal("Keep it brief.", (string?)sent.Body["system"]);
        Assert.Equal("english", (string?)sent.Body["response_language"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(tools), sent.Body["tools"]));
        Assert.Equal("Accra is in Ghana.", (string?)sent.Body["history"]?[1]?["content"]);
        Assert.Null(sent.Body["messages"]);
    }

    [Theory]
    [InlineData("[DONE]", true)]
    [InlineData("{\"context\":\"response_incomplete\"}", false)]
    public async Task MansaVercelStreamFinishesOnlyOnDone(string terminal, bool complete)
    {
        await using var host = await Start(_ => Sse(
            """{"context":"stream_chunk","id":"mansa-turn","content":"Hello from Accra"}""",
            """{"context":"stream_chunk","id":"mansa-turn","sources":["https://example.test/accra"],"meta":{"model":"mansa-ai","finishReason":"stop","usage":{"promptTokens":11,"completionTokens":4,"totalTokens":15}}}""",
            terminal));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"mansa/mansa-ai","messages":[{"id":"user-1","role":"user","parts":[{"type":"text","text":"Hello"}]}],"providerMetadata":{"mansa":{"tools":[{"type":"web_search"}]}}}
            """, Mansa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Hello from Accra", wire);
        if (complete) Assert.Contains("https://example.test/accra", wire);
        else Assert.Contains("\"type\":\"error\"", wire);
        var sent = Assert.Single(host.Requests);
        Assert.True(sent.Stream);
        Assert.Equal("web_search", (string?)sent.Body!["tools"]?[0]?["type"]);
    }

    [Fact]
    public async Task MansaUsesDocumentedAudioRoutes()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/transcribe" => Json("""{"context":"OK","data":{"transcript":"Jambo","rawTranscript":"jambo","durationSeconds":1.25}}"""),
            "/v1/tts" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([82, 73, 70, 70]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } } },
            _ => throw new InvalidOperationException(req.Path)
        });
        using var upload = new MultipartFormDataContent { { new StringContent("mansa/omniasr"), "model" }, { new StringContent("swahili"), "language" },
            { new ByteArrayContent([82, 73, 70, 70]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav" } };
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", upload, Mansa);
        Assert.Contains("Jambo", await GatewayTests.Success(transcript));
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"mansa/cosyvoice3","input":"Jambo","voice":"female","response_format":"wav","providerOptions":{"mansa":{"language":"swahili"}}}
            """, Mansa);
        Assert.Equal("RIFF", await GatewayTests.Success(speech));
        Assert.Collection(host.Requests, transcribe =>
        {
            Assert.Contains("name=audio", transcribe.RawBody);
            Assert.Contains("swahili", transcribe.RawBody);
        }, voice =>
        {
            Assert.Equal("Jambo", (string?)voice.Body!["text"]);
            Assert.Equal("swahili", (string?)voice.Body["language"]);
            Assert.Null(voice.Body["model"]);
        });
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> upstream)
        => StartAsync(upstream, services => services.AddAmanai().AddMansa(), additionalHttpClients: ["amanai", "amanai-assets", "mansa"]);
}
