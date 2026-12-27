using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class AltareSpeechallTests
{
    private static readonly (string, string) Altare = ("X-Altare-Key", "alt_inf_fixture");
    private static readonly (string, string) Speechall = ("X-Speechall-Key", "speechall-server-test-key");
    private const string SpeechallModels = """
        [{"id":"vendor.live","display_name":"Live","is_available":true,"streamable":true},
         {"id":"vendor.batch","is_available":true,"streamable":false},
         {"id":"vendor.offline","is_available":false,"streamable":true}]
        """;
    private const string AltareModels = """
        {"data":[{"id":"next-chat","type":"chat","context_length":128000,"max_output_tokens":16000,"pricing":{"input":1.4,"cached_input":0.26,"output":4.4}},
          {"id":"next-embed","type":"embedding","pricing":{"input":0.0118}},
          {"id":"next-rank","type":"rerank","pricing":{"input":0.00311}},
          {"id":"next-image","type":"image","pricing":{"image":0.015}},
          {"id":"next-stt","type":"transcription","pricing":{"audio_minute":0.000513}},
          {"id":"next-tts","type":"speech","pricing":{"characters_1k":0.03}}]}
        """;

    [Fact]
    public async Task Speechall_discovers_streamable_models_and_brokers_fresh_tokens_without_audio()
    {
        var minted = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/speech-to-text-models" => FixtureHost.Json(SpeechallModels),
            "/v1/streaming-token" => FixtureHost.Json($$"""{"token":"temporary-{{++minted}}"}"""),
            "/v1/openai-compatible/audio/transcriptions" => FixtureHost.Json("""{"text":"Uploaded audio"}"""),
            "/v1/models" => FixtureHost.Json("""{"data":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var modelsResponse = await host.GetAsync("/v1/models", Speechall);
        var models = (await Body(modelsResponse))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "speechall/vendor.live" && (string?)m?["tags"]?[0] == "realtime");
        Assert.Contains(models, m => (string?)m?["id"] == "speechall/vendor.batch" && m?["tags"]?.AsArray().Count is null or 0);
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "speechall/vendor.offline");

        const string route = "/api/realtime/token/speechall/";
        using var invalid = await host.PostAsync(route + "vendor.batch", "{}", Speechall);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var spoofed = await host.PostAsync(route + "vendor.live", """{"sessionConfig":{"providerOptions":{"speechall":{"url":"wss://untrusted.invalid"}}}}""", Speechall);
        Assert.False(spoofed.IsSuccessStatusCode);
        for (var i = 1; i <= 2; i++)
        {
            using var response = await host.PostAsync(route + "vendor.live",
                """{"sessionConfig":{"providerOptions":{"speechall":{"language":"nl"}}}}""", Speechall, Altare);
            var token = await Body(response);
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            Assert.Equal($"temporary-{i}", (string?)token["token"]);
            Assert.InRange((long)token["expiresAt"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
            Assert.Equal("wss://api.speechall.com/v1/transcribe?model=vendor.live&language=nl&output_format=json", (string?)token["url"]);
            Assert.DoesNotContain(Speechall.Item2, token.ToJsonString());
        }
        Assert.All(host.Requests.Where(r => r.Path == "/v1/streaming-token"), request =>
        {
            Assert.Equal("api.speechall.com", request.Host);
            Assert.Equal("Bearer " + Speechall.Item2, request.Headers["Authorization"]);
            Assert.Null(request.Body);
            Assert.True(string.IsNullOrEmpty(request.RawBody));
            Assert.False(request.Headers.ContainsKey(Altare.Item1));
        });
        using var file = await host.PostAsync("/api/transcriptions", """{"model":"speechall/vendor.batch","audio":"YWJjZA==","mediaType":"audio/wav"}""", Speechall);
        Assert.Equal("Uploaded audio", (string?)(await Body(file))["text"]);
    }

    [Fact]
    public async Task Altare_discovers_public_types_prices_and_voices()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(AltareModels),
            "/v1/models/next-tts" => FixtureHost.Json("""{"id":"next-tts","voices":["test-voice","test-voice"]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Altare);
        var rows = (await Body(response))["data"]!.AsArray();
        JsonNode Model(string id) => rows.Single(row => (string?)row?["id"] == "altare/" + id)!;
        Assert.Equal("language", (string?)Model("next-chat")["type"]);
        Assert.Equal(.00000026m, (decimal?)Model("next-chat")["pricing"]!["input_cache_read"]);
        Assert.Equal("reranking", (string?)Model("next-rank")["type"]);
        Assert.Equal("embedding", (string?)Model("next-embed")["type"]);
        Assert.Contains("$0.015 USD per image", (string?)Model("next-image")["description"]);
        Assert.Contains("$0.000513 USD per audio minute", (string?)Model("next-stt")["description"]);
        Assert.Contains("$0.03 USD per 1,000 characters", (string?)Model("next-tts")["description"]);
        Assert.Equal("voice", (string?)Model("next-tts/test-voice")["tags"]![0]);
        Assert.All(host.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task Altare_chat_fallback_and_stream_usage_are_preserved_and_responses_are_stateless()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(AltareModels),
            "/v1/chat/completions" when (bool?)request.Body?["stream"] == true => Sse("""
                data: {"id":"chat-fixture","object":"chat.completion.chunk","created":1,"model":"answering-model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                data: {"id":"chat-fixture","object":"chat.completion.chunk","created":1,"model":"answering-model","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":4,"total_tokens":16,"cost":0.001}}

                data: [DONE]

                """),
            "/v1/chat/completions" => WithCost("""{"id":"chat-fixture","object":"chat.completion","model":"answering-model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":12,"completion_tokens":4,"total_tokens":16,"cost":0}}""", "0.01"),
            "/v1/responses" when (bool?)request.Body?["stream"] == true => Sse("""
                event: response.completed
                data: {"type":"response.completed","sequence_number":0,"response":{"object":"response","id":"resp-fixture","status":"completed","model":"answering-model","output":[],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3,"cost":0.007}}}

                """),
            "/v1/responses" => WithCost("""{"object":"response","id":"resp-fixture","status":"completed","model":"answering-model","output":[],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}""", "0.003"),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string chat = """{"model":"altare/next-chat","messages":[{"role":"user","content":"hi"}],"models":["fallback"]}""";
        using var completion = await host.PostAsync("/v1/chat/completions", chat, Altare);
        var wire = await Body(completion);
        Assert.Equal("altare/answering-model", (string?)wire["model"]);
        Assert.Equal(0m, (decimal?)wire["usage"]!["cost"]);
        using var stream = await host.PostAsync("/v1/chat/completions", chat.Insert(chat.Length - 1, ",\"stream\":true"), Altare);
        Assert.Contains("\"cost\":0.001", await GatewayTests.Success(stream));
        Assert.All(host.Requests.Where(r => r.Path == "/v1/chat/completions"), request => Assert.Equal("fallback", (string?)request.Body?["models"]?[0]));

        const string responses = """{"model":"altare/next-chat","input":"hi"}""";
        using var result = await host.PostAsync("/v1/responses", responses, Altare);
        Assert.Equal("altare/answering-model", (string?)(await Body(result))["model"]);
        using var events = await host.PostAsync("/v1/responses", responses.Insert(responses.Length - 1, ",\"stream\":true"), Altare);
        Assert.Contains("\"cost\":0.007", await GatewayTests.Success(events));
        using var stored = await host.PostAsync("/v1/responses", responses.Insert(responses.Length - 1, ",\"previous_response_id\":\"old\""), Altare);
        Assert.True(stored.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity);
        var sent = host.Requests.Where(r => r.Path == "/v1/responses").ToArray();
        Assert.Equal(2, sent.Length);
        Assert.All(sent, request => Assert.False((bool)request.Body!["store"]!));

        using var vercel = await host.PostAsync("/api/chat", """
            {"model":"altare/next-chat","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}
            """, Altare);
        var frames = await GatewayTests.Success(vercel);
        Assert.Contains("altare/answering-model", frames);
        Assert.True(frames.Contains("\"cost\":0.001", StringComparison.Ordinal) || frames.Contains("\"cost\":0.007", StringComparison.Ordinal), frames);
    }

    [Fact]
    public async Task Altare_media_routes_keep_request_usage_and_do_not_query_billing()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(AltareModels),
            "/v1/embeddings" => WithCost("""{"model":"next-embed","data":[{"index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2,"cost":0.002}}""", "0.01"),
            "/v1/rerank" => FixtureHost.Json("""{"model":"next-rank","results":[{"index":0,"relevance_score":0.9,"document":{"text":"passage"}}],"usage":{"prompt_tokens":3,"total_tokens":3,"cost":0.004}}"""),
            "/v1/images/generations" => WithCost("""{"created":1,"data":[{"b64_json":"/9j/2Q=="}]}""", "0.015"),
            "/v1/audio/transcriptions" => WithCost("""{"text":"Hello","usage":{"duration":2.5,"cost":0.001}}""", "0.01"),
            "/v1/audio/speech" => Sound(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embedding = await host.PostAsync("/api/embeddings", """{"model":"altare/next-embed","values":["text"]}""", Altare);
        var embeddings = await Body(embedding);
        Assert.Equal(.002m, (decimal?)embeddings["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(2, (int?)embeddings["response"]!["body"]!["usage"]!["total_tokens"]);
        using var reranked = await host.PostAsync("/api/rerank", """{"model":"altare/next-rank","query":"q","documents":{"type":"object","values":[{"text":"passage"}]},"providerOptions":{"altare":{"return_documents":true}}}""", Altare);
        var rank = await Body(reranked);
        Assert.Equal(.004m, (decimal?)rank["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("passage", (string?)rank["response"]!["body"]!["results"]![0]!["document"]!["text"]);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"altare/next-image","prompt":"A test image","size":"256x256"}""", Altare);
        Assert.Equal("/9j/2Q==", (string?)(await Body(image))["data"]![0]!["b64_json"]);
        Assert.Equal("0.015", Assert.Single(image.Headers.GetValues("x-altare-cost")));
        using var transcription = await host.PostAsync("/api/transcriptions", """{"model":"altare/next-stt","audio":"YWJjZA==","mediaType":"audio/wav"}""", Altare);
        Assert.Equal(.001m, (decimal?)(await Body(transcription))["providerMetadata"]!["gateway"]!["cost"]);
        using var speech = await host.PostAsync("/api/speech", """{"model":"altare/next-tts/test-voice","text":"Hello"}""", Altare);
        Assert.Equal(0m, (decimal?)(await Body(speech))["providerMetadata"]!["gateway"]!["cost"]);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/audio/speech");
        Assert.Equal("next-tts", (string?)sent.Body?["model"]);
        Assert.Equal("test-voice", (string?)sent.Body?["voice"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddAltare().AddSpeechall(), additionalHttpClients: ["altare", "speechall"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body + "\n\n", Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Sound()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new("audio/mpeg");
        response.Headers.Add("x-altare-cost", "0");
        return response;
    }
    private static HttpResponseMessage WithCost(string json, string amount)
    {
        var response = FixtureHost.Json(json);
        response.Headers.Add("x-altare-cost", amount);
        return response;
    }
}
