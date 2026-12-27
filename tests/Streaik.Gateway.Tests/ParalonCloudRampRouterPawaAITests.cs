using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class ParalonCloudRampRouterPawaAITests
{
    private static (string, string) Key(string id) => ($"X-{id}-Key", $"{id}-fixture");
    private static readonly (string, string) Pawa = Key("pawaai");
    private static readonly (string, string) Ramp = Key("ramprouter");
    private const string Agent = """{"data":[{"agentReferenceId":"ref","name":"Support","status":"ACTIVE","instruction":"Default instruction","intents":["help"]},{"agentReferenceId":"inactive","status":"INACTIVE"}]}""";

    [Fact]
    public async Task Catalog_preserves_native_IDs_types_and_context_windows()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("paraloncloud.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","name":"Paralon Model","max_context":8192,"owned_by":"vendor"}]}"""),
            ("api.router.com", "/v1/models") => FixtureHost.Json("""[{"id":"vendor:chat:auto","context_length":65536},{"id":"typesafe/jev-latest"}]"""),
            ("api.pawa-ai.com", "/v1/models") => FixtureHost.Json("""
                {"data":[{"name":"vendor/Chat","modelType":"chat","contextLength":4096},{"name":"parser-v2","modelType":"parsing"},
                 {"name":"embed","modelType":"embedding"},{"name":"pawa-tts","modelType":"voice","outputType":"audio"},
                 {"name":"pawa-stt","modelType":"voice","inputType":"audio"}]}
                """),
            ("api.pawa-ai.com", "/v1/agents/view") => FixtureHost.Json(Agent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Pawa, Ramp, Key("paraloncloud"));
        var models = (await Body(configured))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("Paralon Model", (string?)models["paraloncloud/vendor/Model"]!["name"]);
        Assert.Equal(8192, (int?)models["paraloncloud/vendor/Model"]!["context_window"]);
        Assert.Equal(65536, (int?)models["ramprouter/vendor:chat:auto"]!["context_window"]);
        Assert.Equal("decision", (string?)models["ramprouter/typesafe/jev-latest"]!["type"]);
        Assert.Equal("agent", (string?)models["pawaai/agent/ref/vendor/Chat"]!["tags"]![0]);
        Assert.Equal("embedding", (string?)models["pawaai/embed"]!["type"]);
        Assert.Equal("speech", (string?)models["pawaai/pawa-tts"]!["type"]);
        Assert.Equal("transcription", (string?)models["pawaai/pawa-stt"]!["type"]);
        Assert.DoesNotContain(models.Keys, id => id.Contains("inactive", StringComparison.Ordinal) || id == "pawaai/agent/ref/parser-v2");
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + (request.Host switch
        { "api.pawa-ai.com" => Pawa.Item2, "api.router.com" => Ramp.Item2, _ => Key("paraloncloud").Item2 }), request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("paraloncloud", "/v1/chat/completions", false, "/v1/chat/completions")]
    [InlineData("paraloncloud", "/v1/responses", true, "/v1/chat/completions")]
    [InlineData("paraloncloud", "/v1/messages", false, "/v1/chat/completions")]
    [InlineData("paraloncloud", "/api/chat", true, "/v1/chat/completions")]
    [InlineData("ramprouter", "/v1/chat/completions", true, "/v1/chat/completions")]
    [InlineData("ramprouter", "/v1/responses", false, "/v1/responses")]
    [InlineData("ramprouter", "/v1/responses", true, "/v1/responses")]
    [InlineData("ramprouter", "/v1/messages", false, "/v1/chat/completions")]
    [InlineData("ramprouter", "/api/chat", true, "/v1/chat/completions")]
    [InlineData("pawaai", "/v1/chat/completions", true, "/v1/chat/request")]
    [InlineData("pawaai", "/v1/responses", false, "/v1/chat/request")]
    [InlineData("pawaai", "/v1/messages", true, "/v1/chat/request")]
    [InlineData("pawaai", "/api/chat", true, "/v1/chat/request")]
    public async Task Conversational_routes_keep_native_options_and_protect_the_turn(string provider, string route, bool stream, string path)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = path == "/v1/chat/request" ? "/v1/chat/completions" : path }));
        var turn = JsonNode.Parse(route switch
        {
            "/api/chat" => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""",
            "/v1/responses" => """{"input":"Hi"}""",
            _ => """{"messages":[{"role":"user","content":"Hi"}],"max_tokens":32}"""
        })!.AsObject();
        turn["model"] = $"{provider}/vendor/Model";
        turn["stream"] = stream;
        var options = JsonNode.Parse("""{"future_option":{"items":[false,null,3]},"model":"forged","input":"forged","messages":[],"stream":false,"authorization":"forged"}""");
        if (route == "/api/chat") turn["providerMetadata"] = new JsonObject { [provider] = options };
        else turn[provider] = options;
        using var response = await host.PostAsync(route, turn.ToJsonString(), Key(provider));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal($"Bearer {provider}-fixture", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("[false,null,3]", sent.Body["future_option"]!["items"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        if (path == "/v1/responses") Assert.Equal("Hi", (string?)sent.Body["input"]);
        else Assert.NotEmpty(sent.Body["messages"]!.AsArray());
        if (route == path || route == "/v1/chat/completions") Assert.Contains("future_response", output);
    }

    [Fact]
    public async Task RampRouter_decisions_keep_raw_metadata_and_warn_about_required_defaults()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            Assert.Equal("typesafe/jev-latest", (string?)request.Body!["model"]);
            Assert.Equal("[1,null]", request.Body["metadata"]!["route"]!.ToJsonString());
            return FixtureHost.Json("""
                {"model":"typesafe/jev-latest","answers":[{"type":"choice","name":"tag","choice":"yes",
                 "probabilities":[{"value":"yes","probability":0.8},{"value":"no","probability":0.2}]}],
                 "usage":{"input_tokens":3,"output_tokens":1},"trace":{"routes":["test",null]}}
                """);
        });
        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"ramprouter/typesafe/jev-latest","input":"evidence","metadata":{"route":[1,null]},
             "questions":[{"type":"choice","name":"tag","instructions":"Classify","choices":[{"value":"yes"},{"value":"no"}]}]}
            """, Ramp);
        var nativeBody = await Body(native);
        Assert.Equal(4, (int?)nativeBody["usage"]!["total_tokens"]);
        Assert.Equal(0, (int?)nativeBody["answers"]![0]!["confidence"]);
        Assert.NotEmpty(nativeBody["warnings"]!.AsArray());
        Assert.Equal("[\"test\",null]", nativeBody["trace"]!["routes"]!.ToJsonString());

        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"ramprouter/typesafe/jev-latest","state":[{"type":"text","text":"evidence"}],"providerOptions":{"ramprouter":{"metadata":{"route":[1,null]}}},
             "questions":{"tag":{"type":"choice","instructions":"Classify","criteria":{"yes":"matches","no":"other"}}}}
            """, Ramp);
        var sdkBody = await Body(sdk);
        Assert.NotEmpty(sdkBody["warnings"]!.AsArray());
        Assert.Equal("[\"test\",null]", sdkBody["providerMetadata"]!["ramprouter"]!["trace"]!["routes"]!.ToJsonString());
        Assert.Null(sdkBody["providerMetadata"]!["ramprouter"]!["usage"]!["total_tokens"]);

        using var rejected = await host.PostAsync("/v1/decisions", """
            {"model":"ramprouter/typesafe/jev-latest","input":"evidence","service_tier":"flex",
             "questions":[{"type":"predicate","name":"tag","instructions":"Test"}]}
            """, Ramp);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task PawaAI_agent_uses_native_memory_and_preserves_the_response()
    {
        await using var host = await Start(request => request.Path == "/v1/agents/view" ? FixtureHost.Json(Agent)
            : FixtureHost.Json("""{"data":{"request":[{"message":{"content":"agent answer"}}]},"trace":{"provider":[true,null]}}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"pawaai/agent/ref/vendor/Chat","providerMetadata":{"pawaai":{"trace_option":{"raw":[1,null]},"model":"forged","memoryChat":[],"stream":true}},
             "messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"previous question"}]},
                         {"id":"a1","role":"assistant","parts":[{"type":"text","text":"previous answer"}]},
                         {"id":"u2","role":"user","parts":[{"type":"text","text":"latest"}]}]}
            """, Pawa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent answer", wire);
        Assert.Contains("\"provider\":[true,null]", wire);
        var call = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("/v1/agents/chat/request", call.Path);
        Assert.Equal("vendor/Chat", (string?)call.Body!["model"]);
        Assert.Equal("Support", (string?)call.Body["name"]);
        Assert.Equal("latest", (string?)call.Body["message"]!["content"]![0]!["text"]);
        Assert.Equal(2, call.Body["memoryChat"]!.AsArray().Count);
        Assert.False((bool)call.Body["stream"]!);
        Assert.Equal("[1,null]", call.Body["trace_option"]!["raw"]!.ToJsonString());
    }

    [Fact]
    public async Task PawaAI_documents_use_multipart_and_provider_executed_results()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/documents/parse", request.Path);
            Assert.Contains("name=documents; filename=sample.pdf", request.RawBody);
            Assert.Contains("Read this", request.RawBody);
            Assert.Contains("[1,null]", request.RawBody);
            Assert.DoesNotContain("forged", request.RawBody);
            return FixtureHost.Json("""{"data":[{"fileName":"sample.pdf","content":"parsed page","native":{"coords":[1,2]}}],"trace":"document"}""");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"pawaai/parser-v2","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read this"},
             {"type":"file","mediaType":"application/pdf","filename":"sample.pdf","url":"data:application/pdf;base64,QUJD"}]}],
             "providerMetadata":{"pawaai":{"native":[1,null],"model":"forged","documents":"forged","authorization":"forged"}}}
            """, Pawa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("pawa_document_parse", wire);
        Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Contains("\"coords\":[1,2]", wire);
        Assert.Contains("parsed page", wire);
    }

    [Fact]
    public async Task PawaAI_audio_models_work_on_the_Vercel_chat_route()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/voice/text-to-speech" => Audio(),
            "/v1/voice/speech-to-text" => FixtureHost.Json("""{"data":{"transcriptions":{"transcript":"spoken text"}},"native":[true,null]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/chat", """
            {"model":"pawaai/pawa-tts","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Speak"}]}]}
            """, Pawa);
        var speechWire = await GatewayTests.Success(speech);
        Assert.Contains("AQID", speechWire);
        Assert.Contains("\"providerExecuted\":true", speechWire);
        using var transcription = await host.PostAsync("/api/chat", """
            {"model":"pawaai/pawa-stt","messages":[{"id":"u","role":"user","parts":[
                {"type":"file","mediaType":"audio/wav","filename":"audio.wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Pawa);
        var transcriptionWire = await GatewayTests.Success(transcription);
        Assert.Contains("spoken text", transcriptionWire);
        Assert.Contains("\"native\":[true,null]", transcriptionWire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task PawaAI_media_keeps_native_payloads_and_buffers_transcription_before_framing()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/vectors/embedding" => FixtureHost.Json("""{"data":{"embeddings":[[0.1,0.2]]},"trace":{"nested":[null,9]}}"""),
            "/v1/voice/text-to-speech" => Audio(),
            "/v1/voice/speech-to-text" => FixtureHost.Json("""{"data":{"transcriptions":[{"transcript":"hello world","speaker":2}]},"vendor":{"trace":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embeddings = await host.PostAsync("/api/embeddings", """
            {"model":"pawaai/embed","values":["hello"],"providerOptions":{"pawaai":{"lang":"ha","sentences":[],"extra":{"a":[1,null]}}}}
            """, Pawa);
        var embeddingResult = await Body(embeddings);
        Assert.Equal("[null,9]", embeddingResult["response"]!["body"]!["trace"]!["nested"]!.ToJsonString());
        var embeddingRequest = Assert.Single(host.Requests);
        Assert.Equal("hello", (string?)embeddingRequest.Body!["sentences"]![0]);
        Assert.Equal("ha", (string?)embeddingRequest.Body["lang"]);
        Assert.Equal("[1,null]", embeddingRequest.Body["extra"]!["a"]!.ToJsonString());

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"pawaai/pawa-tts","text":"speak","outputFormat":"wav","providerOptions":{"pawaai":{"voice":"custom","text":"forged","vendor":{"a":true}}}}
            """, Pawa);
        var speechBody = await Body(speech);
        Assert.Equal("mp3", (string?)speechBody["audio"]!["format"]);
        Assert.Equal("AQID", (string?)speechBody["audio"]!["base64"]);
        var speechRequest = Assert.Single(host.Requests, request => request.Path.EndsWith("text-to-speech", StringComparison.Ordinal));
        Assert.Equal("speak", (string?)speechRequest.Body!["text"]);
        Assert.Equal("custom", (string?)speechRequest.Body["voice"]);
        Assert.True((bool)speechRequest.Body["vendor"]!["a"]!);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("pawaai/pawa-stt"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"language":"Hausa","is_speaker_diarization":true,"config":{"a":[1,null]},"files":"forged"}"""), "pawaai");
        form.Add(new ByteArrayContent([65, 66, 67]) { Headers = { ContentType = new("audio/wav") } }, "file", "test.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, Pawa);
        var transcript = await GatewayTests.Success(transcription);
        Assert.Contains("transcript.text.delta", transcript);
        Assert.Contains("transcript.text.done", transcript);
        Assert.Contains("hello world", transcript);
        var transcriptionRequest = Assert.Single(host.Requests, request => request.Path.EndsWith("speech-to-text", StringComparison.Ordinal));
        Assert.Contains("name=files; filename=test.wav", transcriptionRequest.RawBody);
        Assert.Contains("Hausa", transcriptionRequest.RawBody);
        Assert.Contains("[1,null]", transcriptionRequest.RawBody);
        Assert.DoesNotContain("forged", transcriptionRequest.RawBody);
    }

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/mpeg") } }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddParalonCloud().AddRampRouter().AddPawaAI(),
            additionalHttpClients: ["paraloncloud", "ramprouter", "pawaai"]);
}
