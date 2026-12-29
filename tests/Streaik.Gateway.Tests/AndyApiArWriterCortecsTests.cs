using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AndyApiArWriterCortecsTests
{
    private static readonly (string, string) Andy = ("X-AndyAPI-Key", "andy-fixture");
    private static readonly (string, string) Writer = ("X-ARWriter-Key", "writer-fixture");
    private static readonly (string, string) Cortecs = ("X-Cortecs-Key", "cortecs-fixture");

    [Fact]
    public async Task Listings_preserve_auth_and_merge_routed_models_with_live_models()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host == "api.cortecs.ai"
            ? FixtureHost.Json("""[{"id":"vendor/live"},{"id":"whisper-large-v3"},{"id":"mistral-ocr-4.1"}]""")
            : FixtureHost.Reply(request with { Path = "/v1/models" }), andyApiArWriterCortecs: true);
        using var response = await host.GetAsync("/v1/models", Andy, Writer, Cortecs);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        foreach (var id in new[] { "andyapi/vendor/Model", "arwriter/vendor/Model", "cortecs/vendor/live", "cortecs/speed", "cortecs/balanced", "cortecs/cost", "cortecs/mistral-ocr-4.1" })
            Assert.Equal("language", (string?)models[id]!["type"]);
        Assert.Equal("speech", (string?)models["cortecs/chatterbox-turbo"]!["type"]);
        Assert.Equal("transcription", (string?)models["cortecs/whisper-large-v3"]!["type"]);
        var andy = host.Requests.Single(request => request.Host == "andy.mindcraft-ce.com");
        Assert.Equal("/api/v1/models", andy.Path);
        Assert.False(andy.Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer writer-fixture", host.Requests.Single(request => request.Host == "api.arwriter.ai").Headers["Authorization"]);
        var catalog = host.Requests.Where(request => request.Host == "api.cortecs.ai").ToArray();
        Assert.Contains(catalog, request => request.Path == "/v1/models?tag=Image-Gen");
        Assert.Contains(catalog, request => request.Path == "/v1/models?tag=Image-Edit");
        Assert.Contains(catalog, request => request.Path == "/v1/models?tag=Decision");
        Assert.Contains(catalog, request => request.Path == "/v1/models?tag=Rerank");
        Assert.All(catalog, request => Assert.Equal("Bearer cortecs-fixture", request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("andyapi", "/v1/chat/completions", false)]
    [InlineData("andyapi", "/v1/responses", true)]
    [InlineData("andyapi", "/v1/messages", false)]
    [InlineData("andyapi", "/api/chat", true)]
    [InlineData("arwriter", "/v1/chat/completions", true)]
    [InlineData("arwriter", "/v1/responses", false)]
    [InlineData("arwriter", "/v1/messages", true)]
    [InlineData("arwriter", "/api/chat", true)]
    public async Task Compatible_chat_bridges_pass_unknown_fields_without_overriding_controls(string provider, string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Reply(request with { Path = "/v1/chat/completions" }),
            andyApiArWriterCortecs: true);
        var options = JsonNode.Parse("""{"custom":{"items":[true,null]},"model":"forged","messages":[],"stream":false,"authorization":"forged"}""");
        var request = Turn(route, $"{provider}/vendor/model", stream, options, provider);
        var andy = provider == "andyapi";
        var auth = andy && route != "/v1/chat/completions" ? new[] { Andy } : andy ? [] : new[] { Writer };
        using var response = await host.PostAsync(route, request, auth);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        var native = Assert.Single(host.Requests);
        Assert.Equal(andy ? "andy.mindcraft-ce.com" : "api.arwriter.ai", native.Host);
        Assert.Equal(andy ? "/api/v1/chat/completions" : "/v1/chat/completions", native.Path);
        Assert.Equal(auth.Length == 0 ? null : $"Bearer {auth[0].Item2}", native.Headers.GetValueOrDefault("Authorization"));
        Assert.Equal("vendor/model", (string?)native.Body!["model"]);
        Assert.Equal(stream, (bool?)native.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(options!["custom"], native.Body["custom"]));
        Assert.Null(native.Body["authorization"]);
        if (andy) Assert.Equal("hello", (string?)native.Body["messages"]![0]!["content"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "/v1/chat/completions", "speed", false)]
    [InlineData("/v1/chat/completions", "/v1/chat/completions", "balanced", true)]
    [InlineData("/v1/responses", "/v1/responses", "cost", false)]
    [InlineData("/api/chat", "/v1/responses", "balanced", true)]
    [InlineData("/v1/messages", "/v1/messages", "vendor/claude", true)]
    public async Task Cortecs_uses_native_protocols_and_authoritative_router_preferences(string route, string upstreamPath, string model, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Method == "GET"
            ? FixtureHost.Json("""{"data":[]}""") : FixtureHost.Reply(request), andyApiArWriterCortecs: true);
        var options = JsonNode.Parse("""{"custom":[1,null],"preference":"forged","model":"forged","stream":false}""");
        using var response = await host.PostAsync(route, Turn(route, $"cortecs/{model}", stream, options, "cortecs"), Cortecs);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var native = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstreamPath, native.Path);
        Assert.Equal("api.cortecs.ai", native.Host);
        Assert.Equal("Bearer cortecs-fixture", native.Headers["Authorization"]);
        Assert.True(JsonNode.DeepEquals(options!["custom"], native.Body!["custom"]));
        Assert.Equal(stream, native.Stream);
        if (model.Contains('/')) Assert.Equal(model, (string?)native.Body["model"]);
        else
        {
            Assert.False(native.Body.AsObject().ContainsKey("model"));
            Assert.Equal(model, (string?)native.Body["preference"]);
        }
    }

    [Fact]
    public async Task Cortecs_chat_converts_reported_cost_without_losing_raw_usage()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"turn","created":1,"model":"real","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,"cost":"1250","router_trace":[1,2]}}
            """), andyApiArWriterCortecs: true);
        using var response = await host.PostAsync("/v1/chat/completions", Turn("/v1/chat/completions", "cortecs/cost", false), Cortecs);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.00125m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("1250", (string?)body["usage"]?["cost"]);
        Assert.Equal(2, (int?)body["usage"]?["router_trace"]?[1]);
    }

    [Fact]
    public async Task Cortecs_embedding_keeps_scoped_options_and_raw_response()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"object":"list","model":"embed","data":[{"object":"embedding","embedding":[0.2,0.3],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"trace":{"id":8}}
            """), andyApiArWriterCortecs: true);
        using var response = await host.PostAsync("/v1/embeddings", """
            {"model":"cortecs/embed","input":"text","cortecs":{"model":"forged","input":"forged","custom":[false,1]}}
            """, Cortecs);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("cortecs/embed", (string?)result["model"]);
        var native = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", native.Path);
        Assert.Equal("embed", (string?)native.Body!["model"]);
        Assert.Equal("text", (string?)native.Body["input"]);
        Assert.Equal(false, (bool?)native.Body["custom"]?[0]);

        using var vercel = await host.PostAsync("/api/embeddings", """
            {"model":"cortecs/embed","values":["text"],"providerOptions":{"cortecs":{"custom":[false,1]}}}
            """, Cortecs);
        var translated = JsonNode.Parse(await GatewayTests.Success(vercel))!;
        Assert.Equal(8, (int?)translated["response"]?["body"]?["trace"]?["id"]);
        Assert.Equal(false, (bool?)host.Requests.Last().Body?["custom"]?[0]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/responses", false)]
    [InlineData("/api/chat", true)]
    public async Task Cortecs_ocr_preserves_document_results_and_provider_options(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"pages":[{"markdown":"fixture OCR text","images":[{"id":"crop.png","image_base64":"AQID"}]}],"usage_info":{"pages_processed":1,"credits":"2.5"},"trace":{"values":[1,null]},"authorization":"cortecs-fixture"}
            """), andyApiArWriterCortecs: true);
        var turn = route switch
        {
            "/v1/responses" => """{"input":[{"role":"user","content":[{"type":"input_file","file_url":"https://docs.example/fixture.pdf"}]}]}""",
            "/v1/messages" => """{"max_tokens":500,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}]}""",
            "/api/chat" => """{"messages":[{"id":"u1","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,AQID"}]}]}""",
            _ => """{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}"""
        };
        var request = JsonNode.Parse(turn)!.AsObject();
        request["model"] = "cortecs/mistral-ocr-4.1";
        request["stream"] = stream;
        var options = JsonNode.Parse("""{"pages":[0],"model":"forged","document":{"type":"forged"},"include_image_base64":false}""");
        if (route == "/api/chat") request["providerMetadata"] = new JsonObject { ["cortecs"] = options };
        else request["cortecs"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Cortecs);
        var result = await GatewayTests.Success(response);
        Assert.Contains("fixture OCR text", result);
        Assert.Contains("crop.png", result);
        if (route == "/api/chat") Assert.Contains("data:image/png;base64,AQID", result);
        Assert.Contains("pages_processed", result);
        Assert.DoesNotContain("cortecs-fixture", result);
        var native = Assert.Single(host.Requests);
        Assert.Equal("/v1/ocr", native.Path);
        Assert.Equal("mistral-ocr-4.1", (string?)native.Body!["model"]);
        Assert.Equal(route == "/v1/chat/completions" ? "image_url" : "document_url", (string?)native.Body["document"]?["type"]);
        Assert.Equal(0, (int?)native.Body["pages"]?[0]);
        Assert.Equal(false, (bool?)native.Body["include_image_base64"]);
    }

    [Fact]
    public async Task Cortecs_ocr_maps_schema_to_annotation_format_and_returns_annotation()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"document_annotation":{"name":"Ada"},"pages":[{"markdown":"raw markdown"}]}
            """), andyApiArWriterCortecs: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"cortecs/mistral-ocr-2512","input":[{"role":"user","content":[{"type":"input_text","text":"Extract the name"},{"type":"input_file","file_url":"https://docs.example/name.pdf"}]}],"text":{"format":{"type":"json_schema","name":"identity","schema":{"type":"object","properties":{"name":{"type":"string"}}}}}}
            """, Cortecs);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("Ada", (string?)JsonNode.Parse((string)body["output"]![0]!["content"]![0]!["text"]!)!["name"]);
        var native = Assert.Single(host.Requests).Body!;
        Assert.Equal("identity", (string?)native["document_annotation_format"]?["json_schema"]?["name"]);
        Assert.Equal("Extract the name", (string?)native["document_annotation_prompt"]);
    }

    [Fact]
    public async Task Cortecs_buffered_audio_and_native_transcript_keep_options_and_result_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/audio/speech" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"fixture transcript","usage":{"audio_duration_seconds":2.5},"segments":[{"start_time":0.5,"end_time":2.5,"text":"fixture transcript"}],"vendor":{"scores":[0.9]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, andyApiArWriterCortecs: true);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"cortecs/chatterbox-turbo","input":"Hello","voice":"voice-one","response_format":"wav","cortecs":{"model":"forged","input":"forged","voice":"forged","style":{"strength":0.6}}}
            """, Cortecs);
        speech.EnsureSuccessStatusCode();
        Assert.Equal("audio/wav", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var native = host.Requests.Single(request => request.Path == "/v1/audio/speech").Body!;
        Assert.Equal("Hello", (string?)native["input"]);
        Assert.Equal("voice-one", (string?)native["voice"]);
        Assert.Equal(0.6, (double?)native["style"]?["strength"]);

        using var transcription = await host.PostAsync("/api/transcriptions", """
            {"model":"cortecs/whisper-large-v3","audio":"AQID","mediaType":"audio/wav","providerOptions":{"cortecs":{"model":"forged","file":"forged","native":{"words":true}}}}
            """, Cortecs);
        var result = JsonNode.Parse(await GatewayTests.Success(transcription))!;
        Assert.Equal("fixture transcript", (string?)result["text"]);
        Assert.Contains("scores", result.ToJsonString());
        Assert.Equal(2.5, (double?)result["durationInSeconds"]);
        Assert.Equal(0.5, (double?)result["segments"]?[0]?["startSecond"]);
        var form = host.Requests.Single(request => request.Path == "/v1/audio/transcriptions").RawBody!;
        Assert.Contains("whisper-large-v3", form);
        Assert.Contains("{\"words\":true}", form);
        Assert.DoesNotContain("forged", form);
    }

    [Fact]
    public async Task Cortecs_native_audio_streams_use_existing_event_routes()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/audio/speech" => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID"}""",
                """{"type":"speech.audio.done","usage":{"input_tokens":2,"output_tokens":3},"native_id":"speech_1"}"""),
            "/v1/audio/transcriptions" => FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"fixture"}""",
                """{"type":"transcript.text.done","text":"fixture","native_id":"stt_1"}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, andyApiArWriterCortecs: true);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"cortecs/chatterbox-turbo","input":"Hello","voice":"voice-one","stream_format":"sse"}
            """, Cortecs);
        var speechWire = await GatewayTests.Success(speech);
        Assert.Contains("speech.audio.delta", speechWire);
        Assert.Contains("AQID", speechWire);
        Assert.Contains("speech.audio.done", speechWire);
        Assert.Equal("sse", (string?)host.Requests.Single().Body!["stream_format"]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("cortecs/whisper-large-v3"), "model");
        form.Add(new StringContent("true"), "stream");
        using var bytes = new ByteArrayContent([1, 2, 3]);
        bytes.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(bytes, "file", "fixture.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, Cortecs);
        var transcriptionWire = await GatewayTests.Success(transcription);
        Assert.Contains("transcript.text.delta", transcriptionWire);
        Assert.Contains("stt_1", transcriptionWire);
    }

    private static string Turn(string route, string model, bool stream, JsonNode? options = null, string provider = "cortecs")
    {
        var body = JsonNode.Parse(route switch
        {
            "/v1/responses" => """{"input":"hello"}""",
            "/v1/messages" => """{"max_tokens":256,"messages":[{"role":"user","content":"hello"}]}""",
            "/api/chat" => """{"messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":[{"type":"text","text":"hello"}]}]}"""
        })!.AsObject();
        body["model"] = model;
        body["stream"] = stream;
        if (options is not null)
        {
            if (route == "/api/chat") body["providerMetadata"] = new JsonObject { [provider] = options.DeepClone() };
            else body[provider] = options.DeepClone();
        }
        return body.ToJsonString();
    }
}
