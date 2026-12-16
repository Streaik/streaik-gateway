using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.AgentDiscuss;
using Streaik.Providers.Blink;
using Streaik.Providers.CamelAI;
using Streaik.Responses;

namespace Streaik.Gateway.Tests;

public sealed class AgentDiscussCamelAIBlinkTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Web = "/api/chat";
    private const string DomainPath = "/api/agentic-api/domains";
    private const string AgentPath = "/v1/agents/demo";
    private const string BlinkPath = "/api/v1/ai";
    private const string Raw = "[false,null,9007199254740993]";
    private static readonly (string, string) Discuss = ("X-AgentDiscuss-Key", "fixture-discuss");
    private static readonly (string, string) Camel = ("X-CamelAI-Key", "fixture-camel");
    private static readonly (string, string) Blink = ("X-Blink-Key", "fixture-blink");

    [Fact]
    public async Task Catalog_prefixes_live_capabilities_agents_and_media_without_following_discovery_links()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.agentdiscuss.com", DomainPath) => FixtureHost.Json("""[{"domainKey":"demo","status":"live"},{"domainKey":"hidden","status":"draft"},{"domainKey":"..","status":"live"}]"""),
            ("api.agentdiscuss.com", DomainPath + "/demo/capabilities") => FixtureHost.Json("""
                [{"domainKey":"demo","capabilityId":"lookup","label":"Lookup","status":"live","executeEndpoint":"https://ignored.example/"},
                 {"domainKey":"elsewhere","capabilityId":"other","status":"live","executeEndpoint":"https://ignored.example/"}]
                """),
            ("run.camelai.com", "/v1/agents") => FixtureHost.Json("""[{"id":"demo","name":"Demo","model":"native"},{"id":"bad/path"}]"""),
            ("core.blink.new", BlinkPath + "/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/model","name":"Blink catalog","context_window":12000,"max_tokens":500,"pricing":{"input":"0.00003","output":0.00004}},
                         {"id":"vendor/paint","type":"image"},{"id":"vendor/vector","modality":"embedding"}]}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Discuss, Camel, Blink);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(m => (string)m!["id"]!);
        Assert.Contains("agentdiscuss/demo/lookup", models.Keys);
        Assert.DoesNotContain("agentdiscuss/demo/other", models.Keys);
        Assert.Contains("camelai/agents/demo", models.Keys);
        Assert.DoesNotContain("camelai/agents/bad/path", models.Keys);
        Assert.Equal("image", (string?)models["blink/vendor/paint"]!["type"]);
        Assert.Equal("embedding", (string?)models["blink/vendor/vector"]!["type"]);
        Assert.Equal("speech", (string?)models["blink/tts-1-hd/nova"]!["type"]);
        Assert.Equal(12000, (int?)models["blink/vendor/model"]!["context_window"]);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.StartsWith("Bearer fixture-", r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Chat, true)]
    [InlineData(Web, true)]
    public async Task AgentDiscuss_executes_once_with_scoped_json_and_keeps_provider_tool_metadata(string route, bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(("api.agentdiscuss.com", DomainPath + "/demo/capabilities/lookup/execute", "POST"), (r.Host, r.Path, r.Method));
            Assert.Equal("Bearer fixture-discuss", r.Headers["Authorization"]);
            Assert.Equal(Raw, r.Body!["future"]!.ToJsonString());
            Assert.Equal("user", (string?)r.Body["priority"]);
            Assert.False(r.Body.AsObject().ContainsKey("domainKey"));
            Assert.False(r.Body.AsObject().ContainsKey("authorization"));
            return FixtureHost.Json($$"""{"success":true,"provider":"fixture","creditsCharged":3,"providerMessageId":"trace","result":{"future":{{Raw}}},"apiKey":"fixture-discuss"}""");
        });
        var payload = Request(route, "agentdiscuss/demo/lookup", "{\"priority\":\"user\"}", stream, "agentdiscuss",
            $$"""{"future":{{Raw}},"priority":"metadata","domainKey":"spoof","authorization":"spoof"}""");
        using var response = await host.PostAsync(route, payload, Discuss);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("creditsCharged", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("fixture-discuss", wire);
        if (route == Web) Assert.True((bool?)GatewayTests.Part(wire, "tool-output-available")["providerExecuted"]);
        if (route == Responses && stream) Assert.Contains("response.completed", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AgentDiscuss_rejects_invalid_routes_and_non_object_input_before_dispatch()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("unexpected upstream request"));
        foreach (var (id, input) in new[] { ("agentdiscuss/demo/bad%2Froute", "{}"), ("agentdiscuss/demo/lookup", "[]") })
        {
            using var response = await host.PostAsync(Responses, Request(Responses, id, input, false, "agentdiscuss", "{}"), Discuss);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task AgentDiscuss_upstream_failure_does_not_publish_a_successful_tool_result()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"success":false,"error":"fixture-discuss"}"""));
        using var response = await host.PostAsync(Responses, Request(Responses, "agentdiscuss/demo/lookup", "{\"query\":1}", false, "agentdiscuss", "{}"), Discuss);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("fixture-discuss", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task CamelAI_uploads_inline_files_maps_schema_and_preserves_raw_metadata()
    {
        await using var host = await Start(r => r.Path switch
        {
            AgentPath + "/uploads/job/note.txt" => Upload(r),
            AgentPath + "/prompt" => Prompt(r),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Responses, $$$$$"""
            {"model":"camelai/agents/demo","input":[{"role":"user","content":[{"type":"input_text","text":"read"},
              {"type":"input_file","filename":"note.txt","file_data":"data:text/plain;base64,aGk="}]}],
             "text":{"format":{"type":"json_schema","name":"result","schema":{"type":"object","properties":{}}}},
             "camelai":{"prompt":{"requestId":"job","future":{{{{{Raw}}}}},"model":"spoof"}}}
            """, Camel);
        var result = await Body(response);
        Assert.Equal("{\"answer\":true}", (string?)result["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal(Raw, result["providerMetadata"]!["camelai"]!["raw"]!["future"]!.ToJsonString());
        Assert.Equal(3, (int?)result["usage"]!["total_tokens"]);
        Assert.All(host.Requests, request => Assert.Equal("Bearer fixture-camel", request.Headers["Authorization"]));

        static HttpResponseMessage Upload(FixtureHost.UpstreamRequest r)
        {
            Assert.Equal("PUT", r.Method);
            Assert.Equal("hi", r.RawBody);
            return FixtureHost.Json("""{"path":"/uploads/note.txt"}""");
        }

        static HttpResponseMessage Prompt(FixtureHost.UpstreamRequest r)
        {
            Assert.Equal("read", (string?)r.Body!["text"]);
            Assert.Equal("/uploads/note.txt", (string?)r.Body["files"]![0]!["path"]);
            Assert.Equal("object", (string?)r.Body["output"]!["schema"]!["type"]);
            Assert.Equal(Raw, r.Body["future"]!.ToJsonString());
            Assert.Null(r.Body["model"]);
            return FixtureHost.Json($$$$$"""{"id":"job","state":"completed","future":{{{{{Raw}}}}},"outcome":{"result":{"output":{"answer":true},"usage":{"input":2,"output":1}}}}""");
        }
    }

    [Theory]
    [InlineData("request", "/requests/prior", "GET", "completed")]
    [InlineData("inputs", "/inputs?state=pending", "GET", "incomplete")]
    [InlineData("answer", "/inputs/q1", "POST", "completed")]
    public async Task CamelAI_control_operations_never_submit_extra_prompts(string operation, string path, string method, string status)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal((AgentPath + path, method), (r.Path, r.Method));
            const string outcome = """{"id":"prior","state":"completed","outcome":{"result":{"reply":"done"}}}""";
            if (operation == "inputs") return FixtureHost.Json("""[{"id":"q1","question":"Continue?"}]""");
            if (operation == "request") return FixtureHost.Json(outcome);
            Assert.Equal("once", r.Headers["Idempotency-Key"]);
            Assert.Equal(Raw, r.Body!["future"]!.ToJsonString());
            return FixtureHost.Json($$"""{"request":{{outcome}}}""");
        });
        using var response = await host.PostAsync(Responses, $$$$"""
            {"model":"camelai/agents/demo","camelai":{"operation":"{{{{operation}}}}","requestId":"prior","inputId":"q1","idempotencyKey":"once","answer":{"future":{{{{Raw}}}}}}}
            """, Camel);
        var result = await Body(response);
        Assert.Equal(status, (string?)result["status"]);
        if (operation == "inputs") Assert.Equal("q1", (string?)result["providerMetadata"]!["camelai"]!["inputs"]![0]!["id"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task CamelAI_stream_isolates_other_runs_and_projects_reasoning_tools_and_files()
    {
        await using var host = await Start(r => r.Path switch
        {
            AgentPath + "/state" => FixtureHost.Json("""{"cursor":5}"""),
            AgentPath + "/prompt" => FixtureHost.Json("""{"id":"job","state":"running"}"""),
            AgentPath + "/requests/job?wait=25" => FixtureHost.Json("""{"id":"job","state":"completed","outcome":{"result":{"reply":"hello!","replyIndex":1}}}"""),
            AgentPath + "/events?snapshot=1&subagents=1" => Events(r),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Web, Request(Web, "camelai/agents/demo", "hello", true, "camelai", """{"subagents":true}"""), Camel);
        var wire = await GatewayTests.Success(response);
        Assert.DoesNotContain("other-run-private", wire);
        var progress = GatewayTests.ProviderProgress(wire, "camelai");
        Assert.Contains(progress, part => part["event"] is JsonObject);
        Assert.Contains(progress, part => (string?)part["requestId"] == "job");
        Assert.Contains("reasoning-delta", wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("https://files.example/hello.txt", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Equal("stop", (string?)GatewayTests.Part(wire, "finish")["finishReason"]);
        Assert.Single(host.Requests, r => r.Path == AgentPath + "/prompt");

        static HttpResponseMessage Events(FixtureHost.UpstreamRequest r)
        {
            Assert.Equal("5", r.Headers["Last-Event-ID"]);
            return FixtureHost.Sse(
                """{"type":"event","requestId":"other","event":{"type":"file_presented","url":"https://files.example/other-run-private"}}""",
                """{"type":"event","requestId":"job","event":{"type":"message_update","index":1,"assistantMessageEvent":{"type":"thinking_delta","delta":"thinking"}}}""",
                """{"type":"event","requestId":"job","event":{"type":"message_update","index":1,"assistantMessageEvent":{"type":"text_delta","delta":"hello"}}}""",
                """{"type":"event","requestId":"job","event":{"type":"tool_execution_start","toolCallId":"t1","toolName":"lookup","args":{"a":1}}}""",
                $$$$"""{"type":"event","requestId":"job","event":{"type":"tool_execution_end","toolCallId":"t1","result":{"future":{{{{Raw}}}}}}}""",
                """{"type":"event","requestId":"job","event":{"type":"file_presented","url":"https://files.example/hello.txt","name":"hello.txt","contentType":"text/plain"}}""",
                """{"type":"response","id":"job","state":"completed"}""");
        }
    }

    [Fact]
    public async Task CamelAI_stream_cancellation_stops_the_event_watcher_and_outcome_poll()
    {
        var transport = new BlockingCamelTransport();
        var services = new ServiceCollection();
        services.AddCamelAI().AddSingleton<IProviderCredentials>(new TestCredentials());
        services.AddHttpClient("camelai").ConfigurePrimaryHttpMessageHandler(() => transport);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IResponsesProvider>("camelai");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = provider.StreamResponseAsync(new ResponseRequest { Model = "agents/demo", Input = new ResponseInput("hi") },
            new Dictionary<string, string>(), cancellation.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.True(await stream.MoveNextAsync());
        var reading = stream.MoveNextAsync().AsTask();
        await Task.WhenAll(transport.Polling.Task, transport.Watching.Task).WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(transport.PollStopped.Task, transport.WatchStopped.Task).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Blink_chat_keeps_compatible_transports_and_option_types(string route, bool stream)
    {
        await using var host = await Start(r => r.Path == BlinkPath + "/models"
            ? FixtureHost.Json("""{"data":[{"id":"vendor/model","type":"language"}]}""") : ChatReply(r));
        using var response = await host.PostAsync(route, Request(route, "blink/vendor/model", "hello", stream, "blink", $$"""{"future":{{Raw}},"model":"spoof","stream":false}"""), Blink);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests, r => r.Path == BlinkPath + "/chat/completions");

        static HttpResponseMessage ChatReply(FixtureHost.UpstreamRequest r)
        {
            Assert.Equal(("core.blink.new", BlinkPath + "/chat/completions"), (r.Host, r.Path));
            Assert.Equal("Bearer fixture-blink", r.Headers["Authorization"]);
            Assert.Equal("vendor/model", (string?)r.Body!["model"]);
            Assert.Equal(Raw, r.Body["future"]!.ToJsonString());
            return FixtureHost.Reply(r with { Path = Chat });
        }
    }

    [Fact]
    public async Task Blink_embeddings_image_edits_speech_and_video_reuse_media_routes_and_preserve_metadata()
    {
        await using var host = await Start(r => r.Path switch
        {
            BlinkPath + "/embeddings" => FixtureHost.Json($$"""{"model":"embed","data":[{"index":0,"object":"embedding","embedding":[0.4]}],"usage":{"prompt_tokens":1,"total_tokens":1},"native":{{Raw}}}"""),
            "/api/v1/upload" => FixtureHost.Json("""{"url":"https://assets.example/input.png"}"""),
            BlinkPath + "/image" => FixtureHost.Json($$"""{"result":{"data":[{"url":"https://assets.example/out.png?sig=private"}]},"native":{{Raw}}}"""),
            BlinkPath + "/speech" => FixtureHost.Json($$"""{"audio_base64":"AQID","format":"wav","native":{{Raw}}}"""),
            BlinkPath + "/video" => FixtureHost.Json($$"""{"result":{"url":"https://assets.example/out.mp4?sig=private"},"native":{{Raw}}}"""),
            "/out.png?sig=private" => Bytes(r, "image/png"),
            "/out.mp4?sig=private" => Bytes(r, "video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var embed = await host.PostAsync("/api/embeddings", """{"model":"blink/embed","values":["hello"]}""", Blink);
        Assert.Contains(Raw, (await Body(embed)).ToJsonString());

        using var generate = await host.PostAsync("/api/images", """{"model":"blink/paint","prompt":"draw"}""", Blink);
        var image = await Body(generate);
        Assert.Equal("data:image/png;base64,AQID", (string?)image["images"]![0]);
        Assert.Equal(Raw, image["providerMetadata"]!["blink"]!["native"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", image.ToJsonString());

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"blink/paint","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true}
            """, Blink);
        var imageStream = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", imageStream);
        Assert.Contains(Raw, imageStream);
        Assert.Equal("AQID", (string?)Assert.Single(host.Requests, r => r.Path == "/api/v1/upload").Body!["data"]);
        Assert.Equal("https://assets.example/input.png", (string?)Assert.Single(host.Requests, r => r.Path == BlinkPath + "/image" && r.Body?["images"] is not null).Body!["images"]![0]);

        using var speech = await host.PostAsync("/api/speech", """{"model":"blink/tts-1-hd/nova","text":"read","voice":"echo","outputFormat":"wav"}""", Blink);
        var audio = await Body(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Equal(Raw, audio["providerMetadata"]!["blink"]!["native"]!.ToJsonString());
        var speechBody = Assert.Single(host.Requests, r => r.Path == BlinkPath + "/speech").Body!;
        Assert.Equal("nova", (string?)speechBody["voice"]);
        Assert.Equal("tts-1-hd", (string?)speechBody["model"]);

        using var video = await host.PostAsync("/api/videos", $$$$"""{"model":"blink/video","prompt":"animate","duration":5,"providerOptions":{"blink":{"future":{{{{Raw}}}},"prompt":"override"}}}""", Blink);
        var started = await Body(video);
        var operation = $"/api/videos/{(string?)started["operation"]}";
        Assert.DoesNotContain("sig=private", started.ToJsonString());
        using var rejected = await host.GetAsync(operation, (Blink.Item1, "wrong-key"));
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        using var done = await host.GetAsync(operation, Blink);
        var status = await Body(done);
        Assert.Equal("AQID", (string?)status["videos"]![0]!["data"]);
        Assert.Equal(Raw, status["providerMetadata"]!["blink"]!["native"]!.ToJsonString());
        var videoBody = Assert.Single(host.Requests, r => r.Path == BlinkPath + "/video").Body!;
        Assert.Equal("animate", (string?)videoBody["prompt"]);
        Assert.Equal("5s", (string?)videoBody["duration"]);
        Assert.Equal(Raw, videoBody["future"]!.ToJsonString());

        static HttpResponseMessage Bytes(FixtureHost.UpstreamRequest r, string mediaType)
        {
            Assert.Equal("assets.example", r.Host);
            Assert.False(r.Headers.ContainsKey("Authorization"));
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return new(HttpStatusCode.OK) { Content = content };
        }
    }

    [Fact]
    public async Task Blink_video_chat_routes_using_the_dynamic_catalog()
    {
        await using var host = await Start(r => r.Path switch
        {
            BlinkPath + "/models" => FixtureHost.Json("""{"data":[{"id":"vendor/animate","modality":"video"}]}"""),
            BlinkPath + "/video" => FixtureHost.Json("""{"result":{"url":"https://assets.example/output.mp4"}}"""),
            "/output.mp4" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Web, Request(Web, "blink/vendor/animate", "animate", true, "blink", "{}"), Blink);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("AQID", wire);
        Assert.Single(host.Requests, r => r.Path == BlinkPath + "/video");
    }

    private static string Request(string route, string model, string text, bool stream, string provider, string raw)
    {
        var body = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (route == Responses) body["input"] = text;
        else if (route == Web) body["messages"] = new JsonArray(new JsonObject { ["id"] = "m", ["role"] = "user",
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) });
        else body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text });
        if (route == Messages) body["max_tokens"] = 32;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(raw) };
        else body[provider] = JsonNode.Parse(raw);
        return body.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddAgentDiscuss().AddCamelAI().AddBlink().AddStreaikReferences(),
            additionalHttpClients: ["agentdiscuss", "camelai", "blink", "blink-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class TestCredentials : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => providerId == "camelai" ? Camel.Item2 : null;
    }

    private sealed class BlockingCamelTransport : HttpMessageHandler
    {
        internal TaskCompletionSource Polling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Watching { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PollStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource WatchStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.PathAndQuery)
            {
                case AgentPath + "/state": return FixtureHost.Json("""{"cursor":5}""");
                case AgentPath + "/prompt": return FixtureHost.Json("""{"id":"job","state":"running"}""");
                case AgentPath + "/requests/job?wait=25": return await Wait(Polling, PollStopped);
                case AgentPath + "/events?snapshot=1": return await Wait(Watching, WatchStopped);
                default: throw new InvalidOperationException(request.RequestUri.PathAndQuery);
            }

            async Task<HttpResponseMessage> Wait(TaskCompletionSource started, TaskCompletionSource stopped)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { stopped.TrySetResult(); }
                throw new InvalidOperationException("Expected cancellation.");
            }
        }
    }
}
