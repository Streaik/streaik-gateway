using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.ParallelAI;
using Streaik.Providers.Poolside;
using Streaik.Providers.RelaxAI;

namespace Streaik.Gateway.Tests;

public sealed class PoolsideRelaxAIParallelTests
{
    private static readonly (string, string) Poolside = ("x-poolside-key", "poolside-fixture");
    private static readonly (string, string) RelaxAI = ("x-relaxai-key", "relaxai-fixture");
    private static readonly (string, string) Parallel = ("x-parallel-key", "parallel-fixture");
    private const string ChatResult = """
        {"id":"chat-1","model":"vendor/chat","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_reply":{"quality":[true,2]}}
        """;
    private const string ChatChunk = """
        {"id":"chat-1","model":"vendor/chat","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_reply":{"quality":[true,2]}}
        """;
    private const string TaskRun = """{"run_id":"trun_1","interaction_id":"interaction_1","status":"running"}""";
    private const string TaskResult = """
        {"run":{"run_id":"trun_1","status":"completed"},"output":{"type":"json","content":{"answer":"yes","score":2},"basis":[{"field":"answer","citations":[{"url":"https://example.com/source","title":"Evidence","excerpts":["snippet"]}]}]},"usage":{"input_tokens":4,"output_tokens":2},"future":{"flag":true},"api_key":"parallel-fixture"}
        """;

    [Fact]
    public async Task Discovery_keeps_poolside_limits_and_lists_native_models_by_modality()
    {
        await using var host = await Start(request => request.Host switch
        {
            "inference.poolside.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/chat","name":"Chat","context_length":8192,"max_completion_tokens":512}]}"""),
            "api.relax.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/chat"},{"id":"other/embeddings","type":"embedding"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", Poolside, RelaxAI, Parallel);
        var models = (await Json(response))["data"]!.AsArray();
        var poolside = Assert.Single(models, model => (string?)model!["id"] == "poolside/vendor/chat");
        Assert.Equal(8192, (int?)poolside!["context_window"]);
        Assert.Equal(512, (int?)poolside["max_tokens"]);
        Assert.Contains(models, model => (string?)model!["id"] == "relaxai/vendor/chat-deep-research");
        Assert.Contains(models, model => (string?)model!["id"] == "relaxai/voxtral-small-24b-2507" && (string?)model["type"] == "transcription");
        Assert.Contains(models, model => (string?)model!["id"] == "relaxai/other/embeddings" && (string?)model["type"] == "embedding");
        Assert.Equal(new[] { "decision", "language" }, models.Where(model => (string?)model!["id"] == "parallel/parallel")
            .Select(model => (string?)model!["type"]).Order().ToArray());
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
        Assert.Equal("Bearer poolside-fixture", Assert.Single(host.Requests, request => request.Host == "inference.poolside.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/api/chat", true)]
    public async Task Poolside_passes_native_metadata_through_existing_chat_bridges(string path, bool stream)
    {
        await using var host = await Start(request => request.Stream ? FixtureHost.Sse(ChatChunk, "[DONE]") : FixtureHost.Json(ChatResult));
        var payload = JsonNode.Parse(path switch
        {
            "/v1/responses" => """{"input":"hi"}""",
            "/v1/messages" => """{"messages":[{"role":"user","content":"hi"}],"max_tokens":32}""",
            "/api/chat" => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hi"}]}"""
        })!.AsObject();
        payload["model"] = "poolside/vendor/chat";
        payload["stream"] = stream;
        payload[path == "/api/chat" ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""
            {"poolside":{"native_config":{"values":[null,true]},"model":"other","authorization":"do-not-forward"},"other":{"ignore":true}}
            """);
        using var response = await host.PostAsync(path, payload.ToJsonString(), Poolside);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_reply", wire);
        var sent = Assert.Single(host.Requests, request => request.Path != "/v1/models");
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.Equal("Bearer poolside-fixture", sent.Headers["Authorization"]);
        Assert.Equal("vendor/chat", (string?)sent.Body!["model"]);
        Assert.True((bool?)sent.Body["native_config"]?["values"]?[1]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["other"]);
    }

    [Fact]
    public async Task RelaxAI_sends_research_buffered_and_preserves_chat_and_embedding_options()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/deep-research" or "/v1/chat/completions" => FixtureHost.Json(ChatResult),
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","embedding":[1.0,2.0],"index":0}],"model":"embed","usage":{"prompt_tokens":2,"total_tokens":2},"native":{"route":"onshore"}}"""),
            _ => FixtureHost.Json("""{"data":[]}""")
        });
        using var research = await host.PostAsync("/v1/chat/completions", """
            {"model":"relaxai/vendor/chat-deep-research","messages":[{"role":"user","content":"hi"}],"stream":true,
             "providerMetadata":{"relaxai":{"advanced":{"web":true},"stream":true,"model":"other"}}}
            """, RelaxAI);
        var frames = await GatewayTests.Success(research);
        Assert.Contains("hello", frames);
        Assert.Contains("[DONE]", frames);
        var researchCall = Assert.Single(host.Requests, request => request.Path == "/v1/deep-research");
        Assert.False(researchCall.Stream);
        Assert.Equal("vendor/chat", (string?)researchCall.Body!["model"]);
        Assert.True((bool?)researchCall.Body["advanced"]?["web"]);

        using var chat = await host.PostAsync("/v1/chat/completions", """{"model":"relaxai/vendor/chat","messages":[{"role":"user","content":"hi"}]}""", RelaxAI);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        Assert.Contains(host.Requests, request => request.Path == "/v1/chat/completions");

        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"relaxai/embed","values":["hi"],"providerOptions":{"relaxai":{"routing":{"region":"eu"},"input":"wrong"}}}
            """, RelaxAI);
        Assert.Contains("onshore", await GatewayTests.Success(embedding));
        var embedCall = Assert.Single(host.Requests, request => request.Path == "/v1/embeddings");
        Assert.Equal("eu", (string?)embedCall.Body!["routing"]?["region"]);
        Assert.Contains("hi", embedCall.Body["input"]!.ToJsonString());
        Assert.DoesNotContain("wrong", embedCall.Body["input"]!.ToJsonString());
    }

    [Fact]
    public async Task RelaxAI_transcribes_multipart_without_overriding_audio_or_leaking_credentials()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transactions", request.Path);
            Assert.Equal("Bearer relaxai-fixture", request.Headers["Authorization"]);
            var raw = request.RawBody!;
            Assert.Contains("name=file", raw);
            Assert.Contains("name=model", raw);
            Assert.Contains("voxtral-small-24b-2507", raw);
            Assert.Contains("verbose_json", raw);
            Assert.Contains("name=known_speaker_names", raw);
            Assert.Contains("Ada", raw);
            Assert.Contains("name=experimental", raw);
            Assert.DoesNotContain("wrong-audio", raw);
            return FixtureHost.Json("""
                {"language":"en","segments":[{"text":"hello","start_second":0.25,"end_second":1.0}],"usage":{"seconds":1.25},"diagnostics":{"detail":3},"api_key":"relaxai-fixture"}
                """);
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"relaxai/voxtral-small-24b-2507","audio":"AQIDBA==","mediaType":"audio/wav",
             "providerOptions":{"relaxai":{"known_speaker_names":["Ada","Ben"],"experimental":{"flags":[false]},"file":"wrong-audio"}}}
            """, RelaxAI);
        var wire = await GatewayTests.Success(response);
        Assert.DoesNotContain("relaxai-fixture", wire);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal("hello", (string?)body["text"]);
        Assert.Equal(1.25, (double?)body["durationInSeconds"]);
        Assert.Equal(0.25, (double?)body["segments"]![0]!["startSecond"]);
        Assert.Equal(3, (int?)body["providerMetadata"]!["relaxai"]!["diagnostics"]!["detail"]);
    }

    [Fact]
    public async Task Parallel_routes_native_chat_and_responses_by_model()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/chat/completions" => FixtureHost.Json(ChatResult),
            "/v1/responses" => FixtureHost.Json("""{"id":"resp_1","object":"response","created_at":1,"model":"parallel","status":"completed","output":[],"native_response":{"flag":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"parallel/speed","messages":[{"role":"user","content":[{"type":"text","text":"hi"}]}],"providerOptions":{"parallel":{"advanced_settings":{"location":"NL"}}}}
            """, Parallel);
        Assert.Contains("native_reply", await GatewayTests.Success(chat));
        var nativeChat = Assert.Single(host.Requests);
        Assert.Equal("hi", (string?)nativeChat.Body!["messages"]![0]!["content"]);
        Assert.Equal("NL", (string?)nativeChat.Body["advanced_settings"]!["location"]);
        Assert.Equal("parallel-fixture", nativeChat.Headers["x-api-key"]);
        using var responses = await host.PostAsync("/v1/responses", """
            {"model":"parallel/parallel","input":"hi","providerOptions":{"parallel":{"native_option":[true,1],"previous_response_id":"resp_previous"}}}
            """, Parallel);
        Assert.Contains("native_response", await GatewayTests.Success(responses));
        var nativeResponse = Assert.Single(host.Requests, request => request.Path == "/v1/responses");
        Assert.Equal("parallel", (string?)nativeResponse.Body!["model"]);
        Assert.Null(nativeResponse.Body["previous_response_id"]);
        Assert.True((bool?)nativeResponse.Body["native_option"]?[0]);
    }

    [Fact]
    public async Task Parallel_native_responses_stream_preserves_citations_and_native_metadata_on_vercel()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/responses", request.Path);
            Assert.True(request.Stream);
            Assert.Equal("NL", (string?)request.Body!["advanced_settings"]!["location"]);
            var completed = JsonNode.Parse("""
                {"type":"response.completed","sequence_number":1,"response":{"id":"resp_1","object":"response","created_at":1,"model":"parallel","status":"completed",
                 "metadata":{"interaction_id":"native_interaction"},"future":{"flag":true},"output":[{"type":"message","id":"msg_1","role":"assistant","status":"completed",
                 "content":[{"type":"output_text","text":"hello","annotations":[{"type":"url_citation","url":"https://example.com","title":"Evidence","start_index":0,"end_index":5,"native":{"field":"answer"}}]}]}]}}
                """)!;
            return FixtureHost.Sse(completed.ToJsonString());
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"parallel/parallel","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],
             "providerMetadata":{"parallel":{"advanced_settings":{"location":"NL"}}}}
            """, Parallel);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("source-url", wire);
        Assert.Contains("https://example.com", wire);
        Assert.Contains("native_interaction", wire);
        Assert.Contains("future", wire);
    }

    [Fact]
    public async Task Parallel_task_results_support_stateless_continuation_and_structured_output()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks/runs" => FixtureHost.Json(TaskRun),
            "/v1/tasks/runs/trun_1/result" => FixtureHost.Json(TaskResult),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/chat/completions", """
            {"model":"parallel/pro","messages":[{"role":"user","content":"hi"}],
             "providerOptions":{"parallel":{"source_policy":{"include_domains":["example.com"]},"processor":"wrong","input":"wrong","enable_events":true,"task_spec":{"input_schema":{"type":"text"}}}},
             "response_format":{"type":"json_schema","json_schema":{"name":"findings","schema":{"type":"object"}}}}
            """, Parallel);
        var wire = await GatewayTests.Success(first);
        Assert.DoesNotContain("parallel-fixture", wire);
        var body = JsonNode.Parse(wire)!;
        var scoped = body["providerMetadata"]!["parallel"]!;
        Assert.Equal("interaction_1", (string?)scoped["interaction_id"]);
        Assert.True((bool?)scoped["result"]!["future"]!["flag"]);
        var choice = body["choices"]![0]!["message"]!;
        Assert.Equal(2, (int?)JsonNode.Parse((string)choice["content"]!)!["score"]);
        Assert.Equal("https://example.com/source", (string?)choice["annotations"]![0]!["url_citation"]!["url"]);
        var firstTask = Assert.Single(host.Requests, item => item.Path == "/v1/tasks/runs").Body!;
        Assert.Equal("pro", (string?)firstTask["processor"]);
        Assert.Equal("hi", (string?)firstTask["input"]);
        Assert.False((bool?)firstTask["enable_events"]);
        Assert.Equal("object", (string?)firstTask["task_spec"]!["output_schema"]!["json_schema"]!["type"]);
        Assert.Equal("text", (string?)firstTask["task_spec"]!["input_schema"]!["type"]);
        var payload = JsonNode.Parse("""{"model":"parallel/pro","messages":[{"role":"user","content":"follow-up"}]}""")!;
        payload["providerMetadata"] = new JsonObject { ["parallel"] = scoped.DeepClone() };
        using var continued = await host.PostAsync("/v1/chat/completions", payload.ToJsonString(), Parallel);
        await GatewayTests.Success(continued);
        var continuation = host.Requests.Last(item => item.Path == "/v1/tasks/runs").Body!;
        Assert.Equal("interaction_1", (string?)continuation["previous_interaction_id"]);
        Assert.Null(continuation["result"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parallel_task_projects_citations_and_format_on_the_responses_bridge(bool stream)
    {
        var terminal = JsonNode.Parse(TaskResult)!;
        terminal["type"] = "task_run.state";
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks/runs" => FixtureHost.Json(TaskRun),
            "/v1/tasks/runs/trun_1/events" => FixtureHost.Sse(terminal.ToJsonString()),
            "/v1/tasks/runs/trun_1/result" when !stream => FixtureHost.Json(TaskResult),
            _ => throw new InvalidOperationException(request.Path)
        });
        var payload = JsonNode.Parse("""
            {"model":"parallel/pro","input":"hi","text":{"format":{"type":"json_schema","name":"findings","schema":{"type":"object"}}}}
            """)!;
        payload["stream"] = stream;
        using var response = await host.PostAsync("/v1/responses", payload.ToJsonString(), Parallel);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("url_citation", wire);
        Assert.Contains("https://example.com/source", wire);
        Assert.Contains("interaction_1", wire);
        if (stream)
        {
            Assert.Contains("response.output_text.annotation.added", wire);
            Assert.Contains("response.completed", wire);
        }
        var native = Assert.Single(host.Requests, request => request.Path == "/v1/tasks/runs").Body!;
        Assert.Equal("object", (string?)native["task_spec"]!["output_schema"]!["json_schema"]!["type"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parallel_task_stream_projects_progress_and_does_not_finish_after_error(bool fail)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks/runs" => FixtureHost.Json(TaskRun),
            "/v1/tasks/runs/trun_1/events" => FixtureHost.Sse(
                """{"type":"task_run.progress_stats","percent":40,"diagnostic":true}""",
                fail ? """{"type":"error","message":"failed parallel-fixture"}""" : """{"type":"task_run.state","run":{"run_id":"trun_1","status":"completed"}}"""),
            "/v1/tasks/runs/trun_1/result" => FixtureHost.Json(TaskResult),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"parallel/pro","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],
             "providerMetadata":{"parallel":{"interaction_id":"previous","mcp_servers":[{"url":"https://example.com/mcp"}]}}}
            """, Parallel);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data-parallel-task-progress", wire);
        Assert.Contains("diagnostic", wire);
        Assert.DoesNotContain("parallel-fixture", wire);
        var create = Assert.Single(host.Requests, request => request.Path == "/v1/tasks/runs");
        Assert.True((bool?)create.Body!["enable_events"]);
        Assert.Equal("previous", (string?)create.Body["previous_interaction_id"]);
        Assert.Equal("https://example.com/mcp", (string?)create.Body["mcp_servers"]?[0]?["url"]);
        if (fail)
        {
            Assert.Contains("error", wire);
            Assert.DoesNotContain("\"type\":\"finish\"", wire);
            Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/result"));
        }
        else
        {
            Assert.Contains("source-url", wire);
            Assert.Contains("interaction_1", wire);
            Assert.Contains("\"type\":\"finish\"", wire);
        }
    }

    [Fact]
    public async Task Parallel_decisions_preserve_keyed_answers_and_native_citations()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            Assert.Equal("parallel-fixture", request.Headers["x-api-key"]);
            Assert.Equal("fast", (string?)request.Body!["mode"]);
            Assert.Equal("noul", (string?)request.Body["questions"]!["flag"]!["type"]);
            Assert.Equal("NL", (string?)request.Body["advanced_settings"]!["location"]);
            Assert.Null(request.Body["model"]);
            return FixtureHost.Json("""
                {"decision_id":"dec_1","answers":{"flag":{"type":"noul","noul":0.8}},"usage":{"input_tokens":3,"output_tokens":1},
                 "citations":[{"url":"https://example.com"}],"future":{"n":2},"api_key":"parallel-fixture"}
                """);
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"parallel/parallel","state":[{"type":"json","value":{"document":"evidence"}}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}},
             "providerOptions":{"parallel":{"advanced_settings":{"location":"NL","include_excerpts":true},"stream":true}}}
            """, Parallel);
        var wire = await GatewayTests.Success(response);
        Assert.DoesNotContain("parallel-fixture", wire);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal(0.8, (double?)body["answers"]!["flag"]!["probability"]);
        Assert.Equal("dec_1", (string?)body["response"]!["id"]);
        Assert.Equal(3, (int?)body["usage"]!["inputTokens"]);
        Assert.Equal("https://example.com", (string?)body["providerMetadata"]!["parallel"]!["citations"]![0]!["url"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddPoolside().AddRelaxAI().AddParallel(),
            additionalHttpClients: ["poolside", "relaxai", "parallel"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
