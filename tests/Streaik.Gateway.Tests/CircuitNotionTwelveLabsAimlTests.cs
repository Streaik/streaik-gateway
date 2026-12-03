using System.Buffers.Binary;
using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class CircuitNotionTwelveLabsAimlTests
{
    private const string Circuit = "circuitnotion";
    private const string Twelve = "twelvelabs";
    private const string Aiml = "aiml";

    [Fact]
    public async Task ModelsAreCredentialGatedAndRetainNativeIdsAndModalities()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.circuitnotion.com", "/v1/models") => CircuitModels(request),
            ("api.aimlapi.com", "/models") => AimlModels(request),
            _ => throw new InvalidOperationException($"Unexpected upstream request {request.Host}{request.Path}.")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("twelvelabs/", await anonymous.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key(Circuit), Key(Twelve), Key(Aiml));
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(item => item!["id"]!.GetValue<string>(), item => item!);
        Assert.Equal("language", models["circuitnotion/team/one"]["type"]!.GetValue<string>());
        Assert.Equal(8192, models["circuitnotion/team/one"]["context_window"]!.GetValue<int>());
        Assert.Equal("embedding", models["twelvelabs/marengo3.0"]["type"]!.GetValue<string>());
        Assert.Contains("twelvelabs/marengo3.5", models.Keys);
        Assert.Equal("video", models["aiml/example/movie"]["type"]!.GetValue<string>());
        Assert.Equal("speech", models["aiml/example/voice"]["type"]!.GetValue<string>());
        Assert.Equal("transcription", models["aiml/example/hear"]["type"]!.GetValue<string>());
        Assert.Equal("image", models["aiml/hunyuan/hunyuan-image-v3-text-to-image"]["type"]!.GetValue<string>());
        Assert.DoesNotContain("aiml/unsupported/document", models.Keys);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"circuitnotion/team/one","stream":true,"messages":[{"role":"user","content":"hi"}],"circuitnotion":{"route":{"region":["rw"]}}}""", true)]
    [InlineData("/v1/responses", """{"model":"circuitnotion/team/one","input":"hi","circuitnotion":{"route":{"region":["rw"]}}}""", false)]
    [InlineData("/v1/messages", """{"model":"circuitnotion/team/one","max_tokens":20,"messages":[{"role":"user","content":"hi"}],"circuitnotion":{"route":{"region":["rw"]}}}""", false)]
    public async Task CircuitNotionUsesChatCompletionsEvenForBridgedProtocols(string route, string body, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.circuitnotion.com", "/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-circuitnotion", request.Headers["Authorization"]);
            Assert.Equal("team/one", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("rw", request.Body["route"]!["region"]![0]!.GetValue<string>());
            Assert.Null(request.Body["circuitnotion"]);
            Assert.Equal(stream, request.Stream);
            return stream ? FixtureHost.Sse("""
                {"id":"c1","object":"chat.completion.chunk","created":10,"model":"team/one","choices":[{"index":0,"delta":{"content":"hey"},"finish_reason":"stop"}],"router_trace":{"names":["one"]}}
                """, "[DONE]") : FixtureHost.Json("""
                {"id":"c1","object":"chat.completion","created":10,"model":"team/one","choices":[{"index":0,"message":{"role":"assistant","content":"hey"},"finish_reason":"stop"}],"router_trace":{"names":["one"]}}
                """);
        });
        using var response = await host.PostAsync(route, body, Key(Circuit), GatewayTests.AnthropicVersion);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.Contains("hey", text);
        Assert.Contains("circuitnotion/team/one", text);
        if (stream) Assert.Contains("[DONE]", text);
        Assert.Contains("router_trace", text);
    }

    [Fact]
    public async Task TwelveLabsBatchesInOrderAndKeepsRawNativeMetadataOnVercel()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.twelvelabs.io", "/v1.3/embed-v2"), (request.Host, request.Path));
            Assert.Equal("fixture-twelvelabs", request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("marengo3.5", request.Body!["model_name"]!.GetValue<string>());
            Assert.Equal("multi_input", request.Body["input_type"]!.GetValue<string>());
            Assert.Equal(256, request.Body["embedding_dimension"]!.GetValue<int>());
            Assert.Equal("preserved", request.Body["multi_input"]!["control"]![0]!.GetValue<string>());
            var input = request.Body["multi_input"]!["input_text"]!.GetValue<string>();
            Assert.Null(request.Body["input"]);
            Assert.Null(request.Body["model"]);
            var response = FixtureHost.Json(input == "first" ? """
                {"data":[{"embedding":[1.5,-2]}],"usage":{"input_tokens":{"text":2}},"trace":{"steps":[{"phase":"first"}]},"apiKey":"fixture-twelvelabs"}
                """ : """
                {"data":[{"embedding":[3]}],"usage":{"input_tokens":{"text":3,"other":1}},"trace":{"steps":[{"phase":"second"}]}}
                """);
            response.Headers.Add("x-request-id", $"trace-{input}");
            response.Headers.Add("Set-Cookie", "private");
            return response;
        });
        using var native = await host.PostAsync("/v1/embeddings", """
            {"model":"twelvelabs/marengo3.5","input":["first","second"],"encoding_format":"base64","dimensions":256,"multi_input":{"control":["preserved"],"input_text":"not used"}}
            """, Key(Twelve));
        var embeddings = await Read(native);
        var base64 = Convert.FromBase64String(embeddings["data"]![0]!["embedding"]!.GetValue<string>());
        Assert.Equal(1.5f, BinaryPrimitives.ReadSingleLittleEndian(base64));
        Assert.Equal(-2f, BinaryPrimitives.ReadSingleLittleEndian(base64.AsSpan(4)));
        Assert.Equal(1, embeddings["data"]![1]!["index"]!.GetValue<int>());
        Assert.Equal(6, embeddings["usage"]!["total_tokens"]!.GetValue<int>());
        using var vercel = await host.PostAsync("/api/embeddings", """
            {"model":"twelvelabs/marengo3.5","values":["first","second"],"providerOptions":{"twelvelabs":{"embedding_dimension":256,"multi_input":{"control":["preserved"]}}}}
            """, Key(Twelve));
        var result = await Read(vercel);
        Assert.Equal(3, result["embeddings"]![1]![0]!.GetValue<double>());
        var upstream = result["response"]!["body"]!["results"]!;
        Assert.Equal("first", upstream[0]!["trace"]!["steps"]![0]!["phase"]!.GetValue<string>());
        Assert.Equal("second", upstream[1]!["trace"]!["steps"]![0]!["phase"]!.GetValue<string>());
        Assert.Null(upstream[0]!["apiKey"]);
        Assert.DoesNotContain("private", result.ToJsonString());
    }

    [Fact]
    public async Task TwelveLabsMarengo30HasNoUsageAndRejectsUnsupportedInputsBeforeTransport()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("text", request.Body!["input_type"]!.GetValue<string>());
            Assert.Equal("hello", request.Body["text"]!["input_text"]!.GetValue<string>());
            return FixtureHost.Json("""{"data":[{"embedding":[1]}]}""");
        });
        using var rejected = await host.PostAsync("/v1/embeddings", """
            {"model":"twelvelabs/marengo3.0","input":"hello","dimensions":128}
            """, Key(Twelve));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Empty(host.Requests);
        using var valid = await host.PostAsync("/v1/embeddings", """{"model":"twelvelabs/marengo3.0","input":"hello"}""", Key(Twelve));
        Assert.Null((await Read(valid))["usage"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AimlImageAndEmbeddingForwardNativeOptionsAndResponseMetadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => AimlImage(request),
            "/v1/embeddings" => AimlEmbedding(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var image = await host.PostAsync("/api/images", """
            {"model":"aiml/hunyuan/hunyuan-image-v3-text-to-image","prompt":"draw","size":"768x512","n":1,
             "providerOptions":{"aiml":{"hunyuan":{"guidance_scale":4,"future":[{"p":true}]},"openai":{"ignored":true}}}}
            """, Key(Aiml));
        var result = await Read(image);
        Assert.Equal("AQID", result["images"]![0]!.GetValue<string>());
        Assert.Equal(1, result["providerMetadata"]![Aiml]!["meta"]!["trace"]![0]!.GetValue<int>());
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"aiml/example/embed","values":["hi"],"providerOptions":{"aiml":{"task":{"kind":"query"}}}}
            """, Key(Aiml));
        Assert.Equal("yes", (await Read(embedding))["response"]!["body"]!["future"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task AimlCatalogRoutesChatAndImagesToTheirSeparateEndpoints()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/models") return AimlModels(request);
            Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
            if (request.Path == "/v1/images/generations")
            {
                Assert.Equal("draw this", request.Body!["prompt"]!.GetValue<string>());
                return FixtureHost.Json("""{"data":[{"b64_json":"AQID"}],"meta":{"trace":["image"]}}""");
            }
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("example/chat", request.Body!["model"]!.GetValue<string>());
            Assert.True(request.Body["future_option"]!["use"]!.GetValue<bool>());
            return FixtureHost.Json("""
                {"id":"c1","object":"chat.completion","created":10,"model":"example/chat","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"aiml_trace":{"steps":[1]}}
                """);
        });
        using var text = await host.PostAsync("/v1/chat/completions", """
            {"model":"aiml/example/chat","messages":[{"role":"user","content":"hi"}],"aiml":{"future_option":{"use":true}}}
            """, Key(Aiml));
        Assert.Equal(1, (await Read(text))["aiml_trace"]!["steps"]![0]!.GetValue<int>());
        using var image = await host.PostAsync("/api/chat", """
            {"id":"c1","model":"aiml/hunyuan/hunyuan-image-v3-text-to-image","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"draw this"}]}]}
            """, Key(Aiml));
        var stream = await image.Content.ReadAsStringAsync();
        Assert.True(image.IsSuccessStatusCode, stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("trace", stream);
        Assert.Single(host.Requests, request => request.Path == "/models");
    }

    [Fact]
    public async Task AimlUpstreamErrorsDoNotExposeTheProviderKey()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/tts", request.Path);
            return FixtureHost.Json("""{"error":{"message":"Rate limited for fixture-aiml"}}""", HttpStatusCode.TooManyRequests);
        });
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"aiml/example/voice","input":"hi","voice":"test"}""", Key(Aiml));
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.DoesNotContain("fixture-aiml", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AimlSpeechDownloadsAudioWithoutCredentialsAndKeepsJsonMetadata()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("x-aiml-key"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } };
            }
            Assert.Equal(("api.aimlapi.com", "/v1/tts"), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
            Assert.Equal("say this", request.Body!["text"]!.GetValue<string>());
            Assert.Equal("example/voice", request.Body["model"]!.GetValue<string>());
            Assert.Equal("wav", request.Body["format"]!.GetValue<string>());
            Assert.True(request.Body["controls"]!["soft"]!.GetValue<bool>());
            return FixtureHost.Json("""
                {"audio":{"url":"https://assets.example.com/out.wav?sig=private-signature"},"meta":{"usage":{"usd_spent":0.01},"trace":[{"version":2,"api_key":"fixture-aiml"}]}}
                """);
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"aiml/example/voice","text":"say this","outputFormat":"wav","providerOptions":{"aiml":{"controls":{"soft":true}}}}
            """, Key(Aiml));
        var result = await Read(response);
        Assert.Equal("AQID", result["audio"]!["base64"]!.GetValue<string>());
        var metadata = result["providerMetadata"]![Aiml]!;
        Assert.Equal(2, metadata["meta"]!["trace"]![0]!["version"]!.GetValue<int>());
        Assert.Null(metadata["meta"]!["trace"]![0]!["api_key"]);
        Assert.DoesNotContain("private-signature", result.ToJsonString());
    }

    [Fact]
    public async Task AimlTranscriptionPollsAndPreservesWordsAndNativeResult()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
            if (request.Path == "/v1/stt/create")
            {
                Assert.Contains("name=audio", request.RawBody!);
                Assert.Contains("example/hear", request.RawBody!);
                Assert.Contains("diarize", request.RawBody!);
                return FixtureHost.Json("""{"generation_id":"stt-id"}""");
            }
            Assert.Equal("/v1/stt/stt-id", request.Path);
            Assert.Equal("GET", request.Method);
            return FixtureHost.Json("""
                {"status":"completed","result":{"metadata":{"duration":1.2,"trace":[{"rank":1}]},
                 "results":{"channels":[{"alternatives":[{"transcript":"words","words":[{"word":"words","start":0.1,"end":0.8}]}]}]}}}
                """);
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"aiml/example/hear","audio":"AQID","mediaType":"audio/wav","providerOptions":{"aiml":{"diarize":true}}}
            """, Key(Aiml));
        var result = await Read(response);
        Assert.Equal("words", result["text"]!.GetValue<string>());
        Assert.Equal(0.8, result["segments"]![0]!["endSecond"]!.GetValue<double>());
        Assert.Equal(1, result["response"]!["body"]!["result"]!["metadata"]!["trace"]![0]!["rank"]!.GetValue<int>());
    }

    [Fact]
    public async Task AimlVideoSupportsPendingAndCompletedOperations()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("/v2/video/generations", request.Path);
                Assert.Equal("example/movie", request.Body!["model"]!.GetValue<string>());
                Assert.Equal("16:9", request.Body["aspect_ratio"]!.GetValue<string>());
                Assert.Equal("data:image/png;base64,AQID", request.Body["image_url"]!.GetValue<string>());
                Assert.True(request.Body["future"]!["switch"]!.GetValue<bool>());
                return FixtureHost.Json("""{"generation_id":"operation/1","trace":{"stage":"create"}}""");
            }
            Assert.Equal("/v2/video/generations?generation_id=operation%2F1", request.Path);
            return Interlocked.Increment(ref polls) == 1 ? FixtureHost.Json("""{"status":"active","trace":{"stage":"pending"}}""")
                : FixtureHost.Json("""{"status":"completed","video":[{"url":"data:video/mp4;base64,AQID"}],"trace":{"stage":"completed"}}""");
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"aiml/example/movie","prompt":"go","aspectRatio":"16:9","image":{"type":"file","mediaType":"image/png","data":"AQID"},"providerOptions":{"aiml":{"future":{"switch":true}}}}
            """, Key(Aiml));
        var started = await Read(start);
        Assert.Equal("create", started["providerMetadata"]![Aiml]!["trace"]!["stage"]!.GetValue<string>());
        var operation = started["operation"]!.GetValue<string>();
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key(Aiml));
        Assert.Equal("pending", (await Read(pending))["status"]!.GetValue<string>());
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key(Aiml));
        var result = await Read(completed);
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.Equal("AQID", result["videos"]![0]!["data"]!.GetValue<string>());
        Assert.Equal("completed", result["providerMetadata"]![Aiml]!["trace"]!["stage"]!.GetValue<string>());
    }

    private static HttpResponseMessage CircuitModels(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("Bearer fixture-circuitnotion", request.Headers["Authorization"]);
        return FixtureHost.Json("""{"data":[{"id":"team/one","context_window":8192,"max_output_tokens":4096,"owned_by":"Team"}]}""");
    }

    private static HttpResponseMessage AimlModels(FixtureHost.UpstreamRequest request)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json("""
            [{"id":"example/chat","type":"chat-completions","info":{"name":"Example chat","contextLength":32000}},
             {"id":"example/movie","type":"video-generations"},{"id":"example/voice","type":"text-to-speech"},
             {"id":"example/hear","type":"speech-to-text"},{"id":"hunyuan/hunyuan-image-v3-text-to-image","type":"image-generations"},
             {"id":"unsupported/document","type":"document"}]
            """);
    }

    private static HttpResponseMessage AimlImage(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
        Assert.Equal(768, request.Body!["image_size"]!["width"]!.GetValue<int>());
        Assert.Equal(4, request.Body["guidance_scale"]!.GetValue<int>());
        Assert.True(request.Body["future"]![0]!["p"]!.GetValue<bool>());
        Assert.Null(request.Body["openai"]);
        return FixtureHost.Json("""{"data":[{"b64_json":"AQID"}],"meta":{"trace":[1]}}""");
    }

    private static HttpResponseMessage AimlEmbedding(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("Bearer fixture-aiml", request.Headers["Authorization"]);
        Assert.Equal("query", request.Body!["task"]!["kind"]!.GetValue<string>());
        return FixtureHost.Json("""{"data":[{"index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"future":["yes"]}""");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), circuitNotionTwelveLabsAiml: true);

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"fixture-{provider}");

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }
}
