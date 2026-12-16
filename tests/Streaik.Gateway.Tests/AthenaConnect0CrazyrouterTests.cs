using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AthenaConnect0CrazyrouterTests
{
    private static readonly (string, string) Athena = ("X-Athena-Key", "athena-fixture-key");
    private static readonly (string, string) Connect0 = ("X-Connect0-Key", "connect0-fixture-key");
    private static readonly (string, string) Crazyrouter = ("X-Crazyrouter-Key", "crazyrouter-fixture-key");
    private const string Account = "/v1/accounts/workspace/agents";
    private const string Agent = "/v1/agents/workspace/assistant";
    private const string Model = "connect0/workspace/agents/assistant";
    private const string Run = "46ed780a-e90c-4905-b3ff-acd463a04514";
    private const string Thread = "5c19a58f-91b2-4900-b431-111b86f0d824";
    private const string AgentId = "581330f4-43df-4ff2-ac8c-c12a4868d9be";

    [Fact]
    public async Task Catalog_only_discovers_models_for_authorized_providers()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/accounts" => FixtureHost.Json("""{"items":[{"slug":"workspace"},{"slug":"../invalid"}]}"""),
            Account => FixtureHost.Json("""{"items":[{"slug":"assistant","display_name":"Assistant"},{"slug":"revoked","status":"revoked"}]}"""),
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/painter","supported_endpoint_types":["image-generation"]},{"id":"text-embedding-3-small"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, athenaConnect0Crazyrouter: true);
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("athena/general", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var authorized = await host.GetAsync("/v1/models", Athena, Connect0, Crazyrouter);
        var models = (await Body(authorized))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!, row => row!);
        Assert.True(models.ContainsKey("athena/general"));
        Assert.True(models.ContainsKey(Model + "/runs/stream"));
        Assert.True(models.ContainsKey("connect0/workspace/agents/revoked/detail"));
        Assert.False(models.ContainsKey("connect0/workspace/agents/revoked"));
        Assert.Equal("image", (string?)models["crazyrouter/vendor/painter"]["type"]);
        Assert.Equal("speech", (string?)models["crazyrouter/suno"]["type"]);
        Assert.Equal("embedding", (string?)models["crazyrouter/text-embedding-3-small"]["type"]);
        Assert.Equal(3, host.Requests.Count);
        foreach (var request in host.Requests) Assert.Equal("Bearer " + (request.Host == "api.connect0.ai" ? Connect0.Item2 : Crazyrouter.Item2), request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("/v1/responses", "\"input\":\"hello\",\"instructions\":\"system\",\"athena\":", "output_text")]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"system\",\"content\":\"system\"},{\"role\":\"user\",\"content\":\"hello\"}],\"athena\":", "chat.completion")]
    [InlineData("/v1/messages", "\"system\":\"system\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"max_tokens\":64,\"athena\":", "end_turn")]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"s\",\"role\":\"system\",\"parts\":[{\"type\":\"text\",\"text\":\"system\"}]},{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}],\"providerMetadata\":{\"athena\":", "text-delta")]
    public async Task Athena_translates_history_and_passes_native_config_and_metadata(string path, string input, string marker)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.athenaintel.com", "/api/v0/agents/general/invoke"), (request.Host, request.Path));
            Assert.Equal(Athena.Item2, request.Headers["X-API-KEY"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("system", (string?)request.Body!["messages"]![0]!["content"]);
            Assert.Equal("hello", (string?)request.Body["messages"]![1]!["content"]);
            Assert.Equal(3, (int?)request.Body["config"]!["future"]![1]);
            Assert.False(request.Body.AsObject().ContainsKey("authorization"));
            return FixtureHost.Json("""{"messages":[{"role":"user","content":"not answer"},{"type":"ai","content":[{"text":"agent answer"}]}],"structured_output":{"unknown":[null,7]},"api_key":"athena-fixture-key"}""");
        }, athenaConnect0Crazyrouter: true);
        var suffix = path == "/api/chat" ? "}" : "";
        using var response = await host.PostAsync(path, "{\"model\":\"athena/general\"," + input
            + """{"config":{"future":[null,3]},"messages":[{"content":"override"}],"authorization":"wrong"}""" + suffix + "}", Athena);
        var result = await GatewayTests.Success(response);
        Assert.Contains(marker, result);
        Assert.Contains("agent answer", result);
        Assert.Contains("structured_output", result);
        Assert.DoesNotContain(Athena.Item2, result);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Athena_buffers_a_single_invocation_with_structured_output_as_fallback_text()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"structured_output":{"value":9}}"""), athenaConnect0Crazyrouter: true);
        using var response = await host.PostAsync("/v1/responses", """{"model":"athena/general","stream":true,"input":"hello"}""", Athena);
        var frames = await GatewayTests.Success(response);
        Assert.Contains("response.output_text.delta", frames);
        Assert.Contains("response.completed", frames);
        Assert.Contains("structured_output", frames);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/responses", "\"input\":\"go\",\"stream\":true,\"connect0\":")]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"go\"}]}],\"providerMetadata\":{\"connect0\":")]
    public async Task Connect0_streams_raw_provider_events_and_authoritative_final_output(string path, string input)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.connect0.ai", request.Host);
            Assert.Equal("Bearer " + Connect0.Item2, request.Headers["Authorization"]);
            if (request.Path == Agent + "/runs")
            {
                Assert.Equal("POST", request.Method);
                Assert.Equal(2, (int?)request.Body!["input"]!["job"]);
                Assert.True((bool?)request.Body["future"]!["option"]);
                Assert.Null(request.Body["wait_seconds"]);
                return RunReply("queued");
            }
            if (request.Path == $"{Account}/{AgentId}/runs/{Run}/stream")
                return new(HttpStatusCode.OK) { Content = new StringContent("id: cursor-7\nevent: update\ndata: {\"unrecognized\":[1,\ndata: null,3]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
            if (request.Path == $"{Agent}/runs/{Run}") return RunReply("succeeded");
            throw new InvalidOperationException(request.Path);
        }, athenaConnect0Crazyrouter: true);
        var suffix = path == "/api/chat" ? "}" : "";
        using var response = await host.PostAsync(path, "{\"model\":\"" + Model + "\"," + input
            + """{"input":{"job":2},"future":{"option":true},"wait_seconds":5}""" + suffix + "}", Connect0);
        var frames = await GatewayTests.Success(response);
        var progress = path == "/api/chat" ? GatewayTests.ProviderProgress(frames, "connect0") : GatewayTests.StreamParts(frames)
            .Where(part => (string?)part["type"] == "response.in_progress")
            .Select(part => part["response"]?["providerMetadata"]?["connect0"]).OfType<JsonObject>();
        Assert.Contains(progress, part => part["events"] is JsonArray events
            && events.Any(item => item?.ToJsonString() is { } json && json.Contains("cursor-7", StringComparison.Ordinal)
                && json.Contains("unrecognized", StringComparison.Ordinal)));
        Assert.Contains("connect0_agent_run", frames);
        Assert.Contains("authoritative answer", frames);
        Assert.Contains(Thread, frames);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("/detail", Agent, "GET")]
    [InlineData("/runs", Agent + "/runs?limit=2&cursor=next%20page&status=succeeded", "GET")]
    [InlineData("/runs/detail", Agent + "/runs/" + Run, "GET")]
    [InlineData("/runs/cancel", Agent + "/runs/" + Run + "/cancel", "POST")]
    [InlineData("/threads", Agent + "/threads?limit=2", "GET")]
    [InlineData("/threads/messages", Agent + "/threads/" + Thread + "/messages", "GET")]
    public async Task Connect0_routes_operations_without_inventing_gateway_endpoints(string suffix, string path, string method)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal((path, method), (request.Path, request.Method));
            return RunReply("succeeded");
        }, athenaConnect0Crazyrouter: true);
        using var response = await host.PostAsync("/v1/responses", $$"""
            {"model":"{{Model}}{{suffix}}","input":"read","connect0":{"run_id":"{{Run}}","thread_id":"{{Thread}}","limit":2,"cursor":"next page","status":"succeeded"} }
            """, Connect0);
        var result = await Body(response);
        Assert.Equal("mcp_call", (string?)result["output"]![0]!["type"]);
        Assert.Equal("succeeded", (string?)result["providerMetadata"]!["connect0"]!["raw"]!["status"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Connect0_replay_resolves_agent_ID_then_polls_the_new_run()
    {
        const string newRun = "73ac11db-0e8e-4e3e-8c3a-4b15fd4f6104";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == Agent) return FixtureHost.Json($$"""{"id":"{{AgentId}}"}""");
            if (request.Path == $"{Account}/{AgentId}/runs/{Run}/replay")
            {
                Assert.Equal("fork", (string?)request.Body!["mode"]);
                Assert.Equal(42, (int?)request.Body["input_override"]!["n"]);
                var queued = RunReply("queued", newRun);
                queued.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
                return queued;
            }
            if (request.Path == $"{Agent}/runs/{newRun}") return RunReply("succeeded", newRun);
            throw new InvalidOperationException(request.Path);
        }, athenaConnect0Crazyrouter: true);
        using var response = await host.PostAsync("/v1/responses", $$"""
            {"model":"{{Model}}/runs/replay","input":"replay","connect0":{"runId":"{{Run}}","mode":"fork","input_override":{"n":42},"wait_seconds":8} }
            """, Connect0);
        var result = await Body(response);
        Assert.Equal(newRun, (string?)result["providerMetadata"]!["connect0"]!["run_id"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]")]
    [InlineData("/v1/responses", "\"input\":\"hello\"")]
    [InlineData("/v1/messages", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"max_tokens\":64")]
    public async Task Crazyrouter_uses_the_requested_native_text_protocol(string path, string input)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer " + Crazyrouter.Item2, request.Headers["Authorization"]);
            if (request.Path == "/v1/models") return FixtureHost.Json("""{"data":[{"id":"vendor/chat"}]}""");
            Assert.Equal(("api.crazyrouter.com", path), (request.Host, request.Path));
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.Equal(4, (int?)request.Body["provider_future"]!["nested"]![1]);
            Assert.False(request.Body.AsObject().ContainsKey("crazyrouter"));
            return path switch
            {
                "/v1/chat/completions" => FixtureHost.Json("""{"id":"chatcmpl-1","object":"chat.completion","model":"vendor/chat","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"response_future":[1,null]}"""),
                "/v1/responses" => FixtureHost.Json("""{"id":"resp_1","object":"response","model":"vendor/chat","status":"completed","created_at":1,"output":[],"response_future":[1,null]}"""),
                _ => FixtureHost.Json("""{"id":"msg_1","type":"message","role":"assistant","model":"vendor/chat","stop_reason":"end_turn","content":[{"type":"text","text":"hello"}],"response_future":[1,null]}""")
            };
        }, athenaConnect0Crazyrouter: true);
        using var response = await host.PostAsync(path, "{\"model\":\"crazyrouter/vendor/chat\"," + input
            + """, "crazyrouter":{"model":"override","provider_future":{"nested":[null,4]}}}""", Crazyrouter);
        Assert.Contains("response_future", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Crazyrouter_preserves_image_rerank_and_embedding_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer " + Crazyrouter.Item2, request.Headers["Authorization"]);
            return request.Path switch
            {
                "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID","seed_detail":{"n":42}}],"details":{"nested":[null,9]}}"""),
                "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.2,0.7]}],"usage":{"prompt_tokens":1,"total_tokens":1},"details":{"nested":[null,9]}}"""),
                "/v1/rerank" => Rerank(request),
                _ => throw new InvalidOperationException(request.Path)
            };
        }, athenaConnect0Crazyrouter: true);
        using var image = await host.PostAsync("/api/images", """
            {"model":"crazyrouter/gpt-image-1","prompt":"draw","seed":42,"providerOptions":{"crazyrouter":{"future":{"kept":true}}}}
            """, Crazyrouter);
        var result = await Body(image);
        Assert.Equal(42, (int?)result["providerMetadata"]!["crazyrouter"]!["data"]![0]!["seed_detail"]!["n"]);
        Assert.True((bool?)Assert.Single(host.Requests).Body!["future"]!["kept"]);
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"crazyrouter/text-embedding-3-small","input":"hello"}""", Crazyrouter);
        Assert.Equal("crazyrouter/text-embedding-3-small", (string?)(await Body(embedding))["model"]);
        using var sdkEmbedding = await host.PostAsync("/api/embeddings", """
            {"model":"crazyrouter/text-embedding-3-small","values":["hello"]}
            """, Crazyrouter);
        Assert.Equal(9, (int?)(await Body(sdkEmbedding))["response"]!["body"]!["details"]!["nested"]![1]);
        using var ranking = await host.PostAsync("/api/rerank", """
            {"model":"crazyrouter/rerank-v1","query":"hello","documents":{"type":"text","values":[{"text":"one"},"two"]},
             "topN":1,"providerOptions":{"crazyrouter":{"return_documents":true,"future":[1,null]}}}
            """, Crazyrouter);
        Assert.Equal(9, (int?)(await Body(ranking))["providerMetadata"]!["crazyrouter"]!["details"]!["nested"]![1]);
    }

    [Fact]
    public async Task Crazyrouter_streams_native_images_and_speech_without_rewrapping_upstream_frames()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer " + Crazyrouter.Item2, request.Headers["Authorization"]);
            if (request.Path == "/v1/audio/speech")
            {
                Assert.Equal("alloy", (string?)request.Body!["voice"]);
                Assert.Equal("sse", (string?)request.Body["stream_format"]);
                return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","native_more":[null,7]}""", """{"type":"speech.audio.done"}""");
            }
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.True((bool?)request.Body!["stream"]);
            return FixtureHost.Sse("""{"type":"image_generation.partial_image","partial_image_index":0,"b64_json":"AQID","native_more":[null,7]}""",
                """{"type":"image_generation.completed","b64_json":"AQID"}""");
        }, athenaConnect0Crazyrouter: true);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"crazyrouter/gpt-image-1","prompt":"draw","stream":true}""", Crazyrouter);
        Assert.Contains("native_more", await GatewayTests.Success(image));
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"crazyrouter/tts-1","input":"say hi","voice":"alloy","stream_format":"sse"}""", Crazyrouter);
        Assert.Contains("native_more", await GatewayTests.Success(speech));
    }

    [Fact]
    public async Task Crazyrouter_Suno_polling_and_audio_delivery_do_not_expose_credentials_or_signed_URLs()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "assets.example.test")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Audio();
            }
            Assert.Equal("Bearer " + Crazyrouter.Item2, request.Headers["Authorization"]);
            if (request.Path == "/suno/submit/music")
            {
                Assert.Equal("compose", (string?)request.Body!["prompt"]);
                Assert.Equal("chirp-v4", (string?)request.Body["mv"]);
                Assert.Equal(9, (int?)request.Body["future"]![1]);
                Assert.Null(request.Body["poll_max_attempts"]);
                return FixtureHost.Json("""{"result":"job-1","trace":[null,3]}""");
            }
            Assert.Equal("/suno/fetch/job-1", request.Path);
            return FixtureHost.Json("""
                {"data":{"task_id":"job-1","status":"complete","data":[{"status":"complete","audio_url":"https://assets.example.test/clip.mp3?signature=private","future":[null,8]}]},"authorization":"crazyrouter-fixture-key"}
                """);
        }, athenaConnect0Crazyrouter: true);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"crazyrouter/suno","text":"","providerOptions":{"crazyrouter":{"prompt":"compose","poll_max_attempts":1,"future":[null,9]}}}
            """, Crazyrouter);
        var result = await Body(response);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        var metadata = result["providerMetadata"]!["crazyrouter"]!;
        Assert.Equal(8, (int?)metadata["raw"]!["data"]!["data"]![0]!["future"]![1]);
        Assert.Equal(3, (int?)metadata["submit"]!["trace"]![1]);
        Assert.DoesNotContain("signature=private", result.ToJsonString());
        Assert.DoesNotContain(Crazyrouter.Item2, result.ToJsonString());
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Unsupported_or_invalid_routes_fail_before_contacting_upstreams()
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Unexpected upstream request."), athenaConnect0Crazyrouter: true);
        using var invalidRun = await host.PostAsync("/v1/responses", $$"""
            {"model":"{{Model}}/runs/detail","input":"read","connect0":{"run_id":"../outside"} }
            """, Connect0);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRun.StatusCode);
        using var edits = await host.PostAsync("/v1/images/edits", """
            {"model":"crazyrouter/gpt-image-1","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Crazyrouter);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edits.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static HttpResponseMessage RunReply(string status, string run = Run) => FixtureHost.Json($$"""
        {"id":"{{run}}","thread_id":"{{Thread}}","agent_id":"{{AgentId}}","status":"{{status}}","output":{"text":"authoritative answer"} }
        """);

    private static HttpResponseMessage Rerank(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("one", (string?)request.Body!["documents"]![0]);
        Assert.Equal(1, (int?)request.Body["top_n"]);
        Assert.True((bool?)request.Body["return_documents"]);
        Assert.Null(request.Body["future"]![1]);
        return FixtureHost.Json("""{"results":[{"index":0,"relevance_score":0.8}],"details":{"nested":[null,9]}}""");
    }

    private static HttpResponseMessage Audio()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
