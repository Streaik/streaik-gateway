using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.GoogleTranslate;
using Streaik.Providers.ReGraph;
using Streaik.Providers.Runtype;

namespace Streaik.Gateway.Tests;

public sealed class GoogleTranslateReGraphRuntypeTests
{
    private static readonly (string, string) Google = ("x-googletranslate-key", "translation-secret");
    private static readonly (string, string) ReGraph = ("x-regraph-key", "compute-secret");
    private static readonly (string, string) Runtype = ("x-runtype-key", "agent-secret");
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Future = """{"items":[false,null,9007199254740993]}""";

    [Fact]
    public async Task Model_listings_keep_local_model_ids_prices_and_opaque_pagination()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/language/translate/v2/languages?target=en" => FixtureHost.Json("""
                {"data":{"languages":[{"language":"pt-BR","name":"Portuguese (Brazil)"},{"language":"pt-br"},{"language":"invalid/path"}]}}
                """),
            "/v1/models" when request.Host == "api.regraph.tech" => FixtureHost.Json("""
                {"models":[{"id":"vendor/chat","context_length":8000,"provider":"upstream","price_per_1k_tokens":0.0012},
                  {"id":"vendor/speech","category":"text-to-speech"},{"id":"vendor/image","type":"image"},
                  {"id":"tts-1","name":"Native Voice"},{"id":"dall-e-3","active":false}]}
                """),
            "/v1/agents?limit=100" => FixtureHost.Json("""
                {"data":[{"id":"a1","name":"First Agent"},{"id":".."}],"pagination":{"hasMore":true,"nextCursor":"10:abc&tail"}}
                """),
            "/v1/agents?limit=100&cursor=10%3Aabc%26tail" => FixtureHost.Json("""
                {"data":[{"id":"a1"},{"id":"a2","name":"Second Agent"}],"pagination":{"hasMore":true,"nextCursor":"10:abc&tail"}}
                """),
            _ => throw Unexpected(request)
        });
        using var response = await host.GetAsync("/v1/models", Google, ReGraph, Runtype);
        var rows = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("Translate to Portuguese (Brazil)", (string?)rows["googletranslate/translate/pt-BR"]!["name"]);
        Assert.Equal(8000, (int?)rows["regraph/vendor/chat"]!["context_window"]);
        Assert.Equal("0.0000012", rows["regraph/vendor/chat"]!["pricing"]!["output"]!.ToString());
        Assert.Equal("speech", (string?)rows["regraph/vendor/speech"]!["type"]);
        Assert.Equal("image", (string?)rows["regraph/vendor/image"]!["type"]);
        Assert.Equal("Native Voice", (string?)rows["regraph/tts-1"]!["name"]);
        Assert.Equal("speech", (string?)rows["regraph/tts-1"]!["type"]);
        Assert.Equal("image", (string?)rows["regraph/sdxl"]!["type"]);
        Assert.Equal("transcription", (string?)rows["regraph/gpt-4o-transcribe"]!["type"]);
        Assert.DoesNotContain("regraph/dall-e-3", rows.Keys);
        Assert.Equal("First Agent", (string?)rows["runtype/agents/a1"]!["name"]);
        Assert.Contains("runtype/agents/a2/execution/events", rows.Keys);
        Assert.DoesNotContain("runtype/agents/..", rows.Keys);
        Assert.All(host.Requests.Where(r => r.Host == "api.runtype.com"), r => Assert.Equal("Bearer agent-secret", r.Headers["Authorization"]));
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests, r => r.Host == "api.regraph.tech").Headers.Keys);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task Google_Translate_sends_latest_user_text_preserving_native_options_and_metadata(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("translation.googleapis.com", "/language/translate/v2"), (request.Host, request.Path));
            Assert.Equal("translation-secret", request.Headers["X-Goog-Api-Key"]);
            Assert.Equal("de", (string?)request.Body!["target"]);
            Assert.Equal("latest", (string?)request.Body["q"]![0]);
            Assert.Equal("en", (string?)request.Body["source"]);
            Assert.Equal(Future, request.Body["future"]?.ToJsonString());
            Assert.False(request.Body.AsObject().ContainsKey("key"));
            Assert.False(request.Body.AsObject().ContainsKey("stream"));
            return FixtureHost.Json($$"""{"data":{"translations":[{"translatedText":"übersetzt","detectedSourceLanguage":"en"}]},"future":{{Future}},"api_key":"translation-secret"}""");
        });
        var input = Input(route, "googletranslate/translate/de", stream);
        SetOptions(input, route, "googletranslate", $$"""{"target":"wrong","q":"wrong","stream":true,"key":"wrong","source":"en","future":{{Future}}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Google);
        var result = await GatewayTests.Success(response);
        Assert.Contains("bersetzt", result);
        Assert.Contains(Future, result);
        Assert.DoesNotContain("translation-secret", result);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task ReGraph_uses_bearer_chat_and_preserves_native_fields(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.regraph.tech", "/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer compute-secret", request.Headers["Authorization"]);
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.Equal(Future, request.Body["future"]?.ToJsonString());
            Assert.Null(request.Body["regraph"]);
            const string fields = "\"id\":\"chatcmpl-r\",\"model\":\"vendor/chat\",\"created\":1";
            var metadata = "\"providerMetadata\":{\"regraph\":{\"trace\":" + Future + "}}";
            return stream ? FixtureHost.Sse($$"""{ {{fields}},"object":"chat.completion.chunk","choices":[{"index":0,"delta":{"role":"assistant","content":"ReGraph output"},"finish_reason":"stop"}],{{metadata}} }""", "[DONE]")
                : FixtureHost.Json($$"""{ {{fields}},"object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"ReGraph output"},"finish_reason":"stop"}],{{metadata}} }""");
        });
        var input = Input(route, "regraph/vendor/chat", stream);
        SetOptions(input, route, "regraph", $$"""{"model":"wrong","stream":{{(!stream).ToString().ToLowerInvariant()}},"future":{{Future}}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), ReGraph);
        var result = await GatewayTests.Success(response);
        Assert.Contains("ReGraph output", result);
        Assert.Contains(Future, result);
    }

    [Fact]
    public async Task ReGraph_defaults_to_inline_images_and_preserves_explicit_urls()
    {
        await using var host = await Start(request => request.Host switch
        {
            "cdn.regraph.tech" => ImageBytes(request),
            _ when request.Path == "/v1/images/generations" => FixtureHost.Json($$"""{"created":5,"data":[{"url":"https://cdn.regraph.tech/asset.png"}],"future":{{Future}}}"""),
            _ => throw Unexpected(request)
        });
        using var inline = await host.PostAsync("/api/images", $$$$"""
            {"model":"regraph/v1/image","prompt":"forest","n":1,"providerOptions":{"regraph":{"future":{{{{Future}}}},"model":"wrong"}}}
            """, ReGraph);
        var body = await Body(inline);
        Assert.Equal("data:image/png;base64,aW1hZ2U=", (string?)body["images"]?[0]);
        Assert.Contains(Future, body["providerMetadata"]!["regraph"]!.ToJsonString());
        var upstream = Assert.Single(host.Requests, r => r.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)upstream.Body!["response_format"]);
        Assert.Equal("v1/image", (string?)upstream.Body["model"]);
        Assert.Equal(Future, upstream.Body["future"]?.ToJsonString());

        using var url = await host.PostAsync("/v1/images/generations", """
            {"model":"regraph/v1/image","prompt":"forest","response_format":"url"}
            """, ReGraph);
        Assert.Equal("https://cdn.regraph.tech/asset.png", (string?)(await Body(url))["data"]?[0]?["url"]);
        Assert.Single(host.Requests, r => r.Host == "cdn.regraph.tech");
    }

    [Fact]
    public async Task ReGraph_decodes_native_speech_and_passes_multipart_transcription()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => FixtureHost.Json($$$"""{"data":{"audio":"data:audio/mpeg;base64,YXVkaW8=","future":{{{Future}}}}}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json($$"""{"text":"transcribed","duration":2.5,"future":{{Future}}}"""),
            _ => throw Unexpected(request)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"regraph/voice","input":"hello","voice":"alloy","regraph":{"future":{{{Future}}},"input":"wrong"}}
            """, ReGraph);
        Assert.Equal("audio", await GatewayTests.Success(speech));
        Assert.Equal("audio/mpeg", speech.Content.Headers.ContentType?.MediaType);
        var spoken = Assert.Single(host.Requests);
        Assert.Equal("hello", (string?)spoken.Body!["input"]);
        Assert.Equal(Future, spoken.Body["future"]?.ToJsonString());

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("regraph/whisper"), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "input.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, ReGraph);
        var wire = await GatewayTests.Success(transcription);
        Assert.Contains("transcribed", wire);
        Assert.Contains(Future, wire);
        var upload = Assert.Single(host.Requests, r => r.Path == "/v1/audio/transcriptions");
        Assert.Contains("input.wav", upload.RawBody);
        Assert.Contains("whisper", upload.RawBody);
        Assert.DoesNotContain("regraph/whisper", upload.RawBody);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Runtype_executes_with_native_options_and_exposes_receipts(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.runtype.com", "/v1/agents/a1/execute"), (request.Host, request.Path));
            Assert.Equal("Bearer agent-secret", request.Headers["Authorization"]);
            Assert.Equal("key-1", request.Headers["Idempotency-Key"]);
            Assert.Equal(stream, (bool?)request.Body!["options"]!["streamResponse"]);
            Assert.Equal(Future, request.Body["future"]?.ToJsonString());
            return request.Stream ? NativeEvents() : FixtureHost.Json($$"""
                {"status":"completed","executionId":"exec-1","conversationId":"c1","result":"agent output","future":{{Future}},"api_key":"agent-secret"}
                """);
        });
        var input = Input(route, "runtype/agents/a1", stream);
        SetOptions(input, route, "runtype", $$$"""
            {"idempotencyKey":"key-1","options":{"streamResponse":{{{(!stream).ToString().ToLowerInvariant()}}}},"body":{"future":{{{Future}}}}}
            """);
        using var response = await host.PostAsync(route, input.ToJsonString(), Runtype);
        var result = await GatewayTests.Success(response);
        Assert.Contains("agent output", result);
        Assert.Contains("runtype-execution-exec-1", result);
        Assert.Contains(Future, result);
        Assert.DoesNotContain("agent-secret", result);
        if (route == Vercel) GatewayTests.AssertNoCustomDataParts(result);
    }

    [Fact]
    public async Task Runtype_detached_receipt_can_replay_events_and_continue_stored_conversation()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/agents/a1/executions/exec-1/events?after=10%3Aopaque%26cursor&conversationId=c1")
            {
                Assert.Equal("GET", request.Method);
                Assert.True(request.Stream);
                return NativeEvents();
            }
            Assert.Equal("/v1/agents/a1/execute", request.Path);
            if (request.Headers.GetValueOrDefault("Prefer") == "respond-async")
                return FixtureHost.Json("""
                    {"status":"queued","executionId":"exec-1","conversationId":"c1","statusUrl":"/v1/executions/exec-1/status"}
                    """, HttpStatusCode.Accepted);
            Assert.Equal("c1", (string?)request.Body!["conversationId"]);
            Assert.Equal("stored", (string?)request.Body["history"]);
            Assert.Equal("new turn", (string?)Assert.Single(request.Body["messages"]!.AsArray())!["content"]);
            return FixtureHost.Json("""{"executionId":"exec-2","conversationId":"c1","result":"continued"}""");
        });
        using var first = await host.PostAsync(Responses, """
            {"model":"runtype/agents/a1","input":"first","runtype":{"respondAsync":true}}
            """, Runtype);
        var result = await Body(first);
        Assert.Equal("queued", (string?)result["status"]);
        var receipt = Assert.Single(result["output"]!.AsArray());

        using var replay = await host.PostAsync(Responses, $$$"""
            {"model":"runtype/agents/a1/execution/events","input":[{{{receipt!.ToJsonString()}}}],"stream":true,"runtype":{"after":"10:opaque&cursor"}}
            """, Runtype);
        var stream = await GatewayTests.Success(replay);
        Assert.Contains("agent output", stream);
        Assert.Contains("cursor/3:tail", stream);
        Assert.Contains("response.completed", stream);
        Assert.Contains("unknown_future", stream);

        using var continuation = await host.PostAsync(Responses, $$$"""
            {"model":"runtype/agents/a1","input":[{"role":"user","content":"old turn"},{{{receipt.ToJsonString()}}},{"role":"user","content":"new turn"}],"runtype":{"history":"stored"}}
            """, Runtype);
        Assert.Contains("continued", await GatewayTests.Success(continuation));
    }

    [Theory]
    [InlineData("runs", "GET", "/v1/runs?conversationId=c1&executionId=exec%2B1&status=queued&status=running")]
    [InlineData("agents/a1/runs", "GET", "/v1/runs?agentId=a1&conversationId=c1&executionId=exec%2B1&status=queued&status=running")]
    [InlineData("executions/status", "GET", "/v1/executions/exec%2B1/status")]
    [InlineData("agents/a1/execution", "GET", "/v1/agents/a1/executions/exec%2B1")]
    [InlineData("agents/a1/execution/cancel", "POST", "/v1/agents/a1/executions/exec%2B1/cancel?conversationId=c1")]
    [InlineData("agents/a1/conversations/events", "GET", "/v1/agents/a1/conversations/c1/events?after=a%3Ab")]
    public async Task Runtype_routes_operations_and_preserves_raw_results(string model, string method, string path)
    {
        await using var host = await Start(request =>
        {
            return FixtureHost.Json($$"""{"status":"ok","future":{{Future}}}""");
        });
        using var response = await host.PostAsync(Responses, $$$"""
            {"model":"runtype/{{{model}}}","input":"operation","runtype":{"executionId":"exec+1","conversationId":"c1","after":"a:b","status":["queued","running"]}}
            """, Runtype);
        var result = await Body(response);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal((method, path), (upstream.Method, upstream.Path));
        Assert.Equal(Future, result["providerMetadata"]?["runtype"]?["raw"]?["future"]?.ToJsonString());
        Assert.Equal("mcp_call", (string?)result["output"]?[0]?["type"]);
    }

    [Fact]
    public async Task Runtype_rejects_cross_origin_status_urls_before_sending_credentials()
    {
        await using var host = await Start(request => throw Unexpected(request));
        using var response = await host.PostAsync(Responses, """
            {"model":"runtype/executions/status","input":"status","runtype":{"executionId":"exec-1","statusUrl":"https://other.example/status"}}
            """, Runtype);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Runtype_vercel_accepts_inline_files_and_returns_media_without_forwarding_credentials()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.runtype.com") return ImageBytes(request);
            var attachment = request.Body!["messages"]![0]!["content"]![1]!;
            Assert.Equal("file", (string?)attachment["type"]);
            Assert.Equal("dGVzdA==", (string?)attachment["data"]);
            return FixtureHost.Sse("""
                {"type":"media_complete","executionId":"exec-1","url":"https://cdn.runtype.com/asset.png","mediaType":"image/png","filename":"asset.png"}
                """, """
                {"type":"execution_complete","executionId":"exec-1"}
                """);
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"runtype/agents/a1","messages":[{"id":"1","role":"user","parts":[
              {"type":"text","text":"Here is a file."},{"type":"file","mediaType":"text/plain","filename":"input.txt","url":"data:text/plain;base64,dGVzdA=="}]}]}
            """, Runtype);
        var wire = await GatewayTests.Success(response);
        var file = GatewayTests.Part(wire, "file");
        Assert.Equal("asset.png", (string?)file["filename"]);
        Assert.Equal("data:image/png;base64,aW1hZ2U=", (string?)file["url"]);
        Assert.Single(host.Requests, r => r.Host == "cdn.runtype.com");
        GatewayTests.AssertNoCustomDataParts(wire);
    }

    private static JsonObject Input(string route, string model, bool stream)
    {
        var input = JsonNode.Parse(route switch
        {
            Responses => """{"input":[{"role":"user","content":"older"},{"role":"assistant","content":"answer"},{"role":"user","content":"latest"}]}""",
            Vercel => """{"messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"older"}]},{"id":"2","role":"assistant","parts":[{"type":"text","text":"answer"}]},{"id":"3","role":"user","parts":[{"type":"text","text":"latest"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"older"},{"role":"assistant","content":"answer"},{"role":"user","content":"latest"}]}"""
        })!.AsObject();
        input["model"] = model;
        if (route != Vercel) input["stream"] = stream;
        if (route == Messages) input["max_tokens"] = 32;
        return input;
    }

    private static void SetOptions(JsonObject input, string route, string provider, string options)
    {
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else input[provider] = JsonNode.Parse(options);
    }

    private static HttpResponseMessage ImageBytes(FixtureHost.UpstreamRequest request)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent("image"u8.ToArray()) { Headers = { ContentType = new("image/png") } } };
    }

    private static HttpResponseMessage NativeEvents() => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$$"""
            id: cursor/1:start
            data: {"type":"text_delta","executionId":"exec-1","conversationId":"c1","id":"t1","delta":"agent output"}

            id: cursor/2:future
            event: unknown_future
            data: {"future":{{{Future}}}}

            id: cursor/3:tail
            data: {"type":"execution_complete","executionId":"exec-1","totalTokens":{"input":2,"output":3}}


            """, Encoding.UTF8, "text/event-stream")
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddGoogleTranslate().AddReGraph().AddRuntype(),
            additionalHttpClients: ["googletranslate", "regraph", "regraph-assets", "runtype", "runtype-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static InvalidOperationException Unexpected(FixtureHost.UpstreamRequest request) => new($"Unexpected upstream: {request.Method} {request.Host}{request.Path}");
}
