using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AIRouterDocsRouterModelScopeTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", WebChat = "/api/chat";
    private const string Generate = "/v1/images/generations", Edit = "/v1/images/edits", Models = "/v1/models";
    private static readonly (string Name, string Value) Router = Key("airouter"), Docs = Key("docsrouter"), Scope = Key("modelscope");
    private const string Completion = """
        {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"vendor/chat",
         "choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
         "native_trace":{"values":[false,7,null]},"usage":{"prompt_tokens":3,"completion_tokens":4,"total_tokens":7}}
        """;
    private const string Chunk = """
        {"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_trace":{"values":[false,7,null]},"usage":{"prompt_tokens":3,"completion_tokens":4,"total_tokens":7}}
        """;

    [Fact]
    public async Task Discovery_uses_the_right_auth_and_preserves_aliases_and_image_types()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.airouter.io", Models) => Bearer(request, Router, FixtureHost.Json("""
                {"data":[{"id":"vendor/chat","owned_by":"vendor"},{"id":"airouter/auto"}]}
                """)),
            ("api.docsrouter.com", Models) => Public(request, FixtureHost.Json("""
                [{"id":"vendor/vision","name":"Vision","context_length":2000,"pricing":{"prompt":"0.01","completion":0.02}},
                 {"id":"quality","name":"Quality"}]
                """)),
            ("api-inference.modelscope.ai", Models) => Bearer(request, Scope, FixtureHost.Json("""
                {"data":[{"id":"vendor/img","name":"Image","tasks":["text-to-image"],"created":71},{"id":"vendor/chat"}]}
                """)),
            _ => throw new InvalidOperationException(request.Path)
        });

        using var response = await host.GetAsync(Models, Router, Docs, Scope);
        var models = (await Json(response))["data"]!.AsArray().Where(row => row?["id"] is not null).ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("vendor", (string?)models["airouter/vendor/chat"]!["owned_by"]);
        Assert.Contains("airouter/auto", models.Keys);
        Assert.DoesNotContain("airouter/airouter/auto", models.Keys);
        foreach (var alias in new[] { "ocr", "quality", "accuracy", "speed", "cost", "balanced" }) Assert.Contains("docsrouter/" + alias, models.Keys);
        var docs = models["docsrouter/vendor/vision"]!;
        Assert.Equal(2000, (int?)docs["context_window"]);
        Assert.Equal(0.02m, (decimal?)docs["pricing"]!["output"]);
        Assert.Equal("image", (string?)models["modelscope/vendor/img"]!["type"]);
        Assert.Equal("language", (string?)models["modelscope/vendor/chat"]!["type"]);
    }

    [Theory]
    [InlineData("airouter", Chat, false)]
    [InlineData("airouter", Responses, false)]
    [InlineData("airouter", Messages, true)]
    [InlineData("airouter", WebChat, true)]
    [InlineData("docsrouter", Chat, true)]
    [InlineData("docsrouter", Responses, false)]
    [InlineData("modelscope", Chat, true)]
    [InlineData("modelscope", Responses, true)]
    [InlineData("modelscope", Messages, false)]
    [InlineData("modelscope", WebChat, true)]
    public async Task Text_routes_preserve_raw_metadata_and_forward_only_selected_provider_options(string provider, string path, bool stream)
    {
        var key = Key(provider);
        var domain = provider switch { "airouter" => "api.airouter.io", "docsrouter" => "api.docsrouter.com", _ => "api-inference.modelscope.ai" };
        await using var host = await Start(request =>
        {
            Assert.Equal(domain, request.Host);
            return request.Path switch
            {
                Models => Bearer(request, key, FixtureHost.Json("""{"data":[{"id":"vendor/chat"}]}""")),
                Chat => Bearer(request, key, request.Stream ? FixtureHost.Sse(Chunk, "[DONE]") : FixtureHost.Json(Completion)),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        var body = JsonNode.Parse(path switch
        {
            Responses => """{"input":"prompt"}""",
            Messages => """{"max_tokens":42,"messages":[{"role":"user","content":"prompt"}]}""",
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"prompt"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"prompt"}]}"""
        })!.AsObject();
        body["model"] = provider + "/vendor/chat";
        var options = JsonNode.Parse("""{"native":{"extra":[1,null,false]},"model":"ignored","stream":false,"api_key":"ignored"}""");
        if (path == WebChat) body["providerMetadata"] = new JsonObject { [provider] = options };
        else { body[provider] = options; body["stream"] = stream; }

        using var response = await host.PostAsync(path, body.ToJsonString(), key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_trace", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("vendor/chat", (string?)sent.Body!["model"]);
        Assert.Equal("[1,null,false]", sent.Body["native"]!["extra"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["api_key"]);
        Assert.Equal(stream && provider != "docsrouter", sent.Stream);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(WebChat)]
    public async Task DocsRouter_OCR_forwards_latest_document_urls_and_inline_bytes_on_each_protocol(string path)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.docsrouter.com", "/v1/ocr"), (request.Host, request.Path));
            var remote = request.Body?["url"] is not null;
            return Bearer(request, Docs, FixtureHost.Json(remote ? """
                {"id":"ocr-url","model":"resolved","result":{"text":"Second heading"},"usage":{"input_tokens":4,"pages":2},"trace":{"x":[3]}}
                """ : """
                {"id":"ocr-pdf","model":"resolved","result":{"text":"First heading"},"usage":{"input_tokens":3,"pages":1},"trace":{"x":[5]}}
                """));
        });
        var body = JsonNode.Parse(path switch
        {
            Chat => """
                {"messages":[{"role":"user","content":[{"type":"file","file":{"file_data":"data:application/pdf;base64,AA=="}}]},
                 {"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"data:application/pdf;base64,AQID"}},
                  {"type":"file","file":{"filename":"two.pdf","file_data":"https://files.example.com/two.pdf"}}]}]}
                """,
            Responses => """
                {"input":[{"role":"user","content":[{"type":"input_file","file_data":"data:application/pdf;base64,AA=="}]},
                 {"role":"user","content":[{"type":"input_file","filename":"one.pdf","file_data":"data:application/pdf;base64,AQID"},
                  {"type":"input_file","filename":"two.pdf","file_url":"https://files.example.com/two.pdf"}]}]}
                """,
            Messages => """
                {"max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AA=="}}]},
                 {"role":"user","content":[{"type":"document","title":"one.pdf","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}},
                  {"type":"document","title":"two.pdf","source":{"type":"url","url":"https://files.example.com/two.pdf"}}]}]}
                """,
            _ => """
                {"messages":[{"id":"old","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,AA=="}]},
                 {"id":"latest","role":"user","parts":[{"type":"file","filename":"one.pdf","mediaType":"application/pdf","url":"data:application/pdf;base64,AQID"},
                  {"type":"file","filename":"two.pdf","mediaType":"application/pdf","url":"https://files.example.com/two.pdf"}]}]}
                """
        })!.AsObject();
        body["model"] = "docsrouter/ocr";
        var native = JsonNode.Parse("""{"docsrouter":{"options":{"output_format":"json","detect_tables":true}}}""")!;
        if (path == WebChat) body["providerMetadata"] = native;
        else { body["docsrouter"] = native["docsrouter"]!.DeepClone(); body["stream"] = path == Messages; }

        using var response = await host.PostAsync(path, body.ToJsonString(), Docs);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("First heading", wire);
        Assert.Contains("Second heading", wire);
        Assert.Contains("ocr-url", wire);
        Assert.Contains("ocr-pdf", wire);
        Assert.Contains("one.pdf", wire);
        Assert.Contains("trace", wire);
        Assert.Collection(host.Requests,
            request => { Assert.Equal("AQID", (string?)request.Body!["base64"]); Assert.Equal("application/pdf", (string?)request.Body["mime_type"]); },
            request => { Assert.Equal("https://files.example.com/two.pdf", (string?)request.Body!["url"]); Assert.Null(request.Body["base64"]); });
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("balanced", (string?)request.Body!["strategy"]);
            Assert.Equal("markdown", (string?)request.Body["options"]!["output_format"]);
            Assert.True((bool?)request.Body["options"]!["detect_tables"]);
        });
        if (path == Chat)
        {
            var json = JsonNode.Parse(wire)!;
            Assert.Equal(7, (int?)json["usage"]!["prompt_tokens"]);
            Assert.Equal(3, (int?)json["providerMetadata"]!["docsrouter"]!["usage"]!["pages"]);
        }
    }

    [Fact]
    public async Task DocsRouter_rejects_missing_or_invalid_inline_data_before_calling_upstream()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var noFile = await host.PostAsync(Chat, """{"model":"docsrouter/speed","messages":[{"role":"user","content":"hello"}]}""", Docs);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noFile.StatusCode);
        using var badFile = await host.PostAsync(Responses, """
            {"model":"docsrouter/ocr","input":[{"role":"user","content":[{"type":"input_file","file_data":"data:application/pdf;base64,^^^"}]}]}
            """, Docs);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badFile.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task ModelScope_image_generation_polls_and_downloads_without_leaking_credentials_or_signed_urls()
    {
        var polls = 0;
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api-inference.modelscope.ai", Generate) => Bearer(request, Scope, FixtureHost.Json("""
                {"task_id":"task 1","submission_trace":{"device":"gpu"}}
                """)),
            ("api-inference.modelscope.ai", "/v1/tasks/task%201") => Bearer(request, Scope, FixtureHost.Json(Interlocked.Increment(ref polls) == 1
                ? """{"task_status":"RUNNING"}"""
                : """{"task_status":"SUCCEED","output_images":["https://images.example.com/file.png?signature=secret"],"billing":{"units":2}}""")),
            ("images.example.com", "/file.png?signature=secret") => Public(request, new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
            }),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Generate, """
            {"model":"modelscope/vendor/img","prompt":"make a drawing","size":"512x512",
             "modelscope":{"model":"ignored","prompt":"ignored","seed":42,"native":{"list":[2,false]}}}
            """, Scope);
        var raw = await GatewayTests.Success(response);
        var result = JsonNode.Parse(raw)!;
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("gpu", (string?)result["providerMetadata"]!["modelscope"]!["submission"]!["submission_trace"]!["device"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["modelscope"]!["task"]!["billing"]!["units"]);
        Assert.DoesNotContain("signature", raw);
        Assert.Collection(host.Requests,
            request =>
            {
                Assert.Equal("true", request.Headers["X-ModelScope-Async-Mode"]);
                Assert.Equal("vendor/img", (string?)request.Body!["model"]);
                Assert.Equal("make a drawing", (string?)request.Body["prompt"]);
                Assert.Equal("512x512", (string?)request.Body["size"]);
                Assert.Equal(42, (int?)request.Body["seed"]);
                Assert.Equal("[2,false]", request.Body["native"]!["list"]!.ToJsonString());
            },
            request => Assert.Equal("image_generation", request.Headers["X-ModelScope-Task-Type"]),
            request => Assert.Equal("image_generation", request.Headers["X-ModelScope-Task-Type"]),
            request => Assert.Equal("images.example.com", request.Host));
    }

    [Theory]
    [InlineData(Generate, "image_generation.completed")]
    [InlineData(Edit, "image_edit.completed")]
    public async Task ModelScope_images_emit_existing_completed_events(string path, string eventType)
    {
        await using var host = await Start(request => Bearer(request, Scope, request.Path switch
        {
            Generate => FixtureHost.Json("""{"task_id":"stream-1"}"""),
            "/v1/tasks/stream-1" => FixtureHost.Json("""
                {"task_status":"SUCCEED","output_images":["data:image/png;base64,AQID","data:image/png;base64,BAUG"],"native_progress":100}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }));
        var body = path == Edit ? """
            {"model":"modelscope/vendor/img","prompt":"edit","stream":true,"images":[{"image_url":"https://images.example.com/input.png"}]}
            """ : """{"model":"modelscope/vendor/img","prompt":"generate","stream":true}""";
        using var response = await host.PostAsync(path, body, Scope);
        var events = await GatewayTests.Success(response);
        Assert.Equal(2, events.Split('\n').Count(line => line.TrimEnd() == $"event: {eventType}"));
        Assert.Contains("AQID", events);
        Assert.Contains("BAUG", events);
        Assert.Contains("native_progress", events);
        var submission = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(path == Edit ? "https://images.example.com/input.png" : null, (string?)submission.Body!["image_url"]);
    }

    private static (string, string) Key(string id) => ($"x-{id}-key", $"fixture-{id}-key");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, airouterDocsRouterModelScope: true);
    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Bearer(FixtureHost.UpstreamRequest request, (string Name, string Value) key, HttpResponseMessage response)
    {
        Assert.Equal($"Bearer {key.Value}", request.Headers.GetValueOrDefault("Authorization"));
        Assert.False(request.Headers.ContainsKey(key.Name));
        return response;
    }

    private static HttpResponseMessage Public(FixtureHost.UpstreamRequest request, HttpResponseMessage response)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Router.Name));
        Assert.False(request.Headers.ContainsKey(Docs.Name));
        Assert.False(request.Headers.ContainsKey(Scope.Name));
        return response;
    }
}
