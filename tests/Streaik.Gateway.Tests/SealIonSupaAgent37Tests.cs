using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SealIonSupaAgent37Tests
{
    private static readonly (string, string) Sea = ("X-Sealion-Key", "fixture-sea-lion");
    private static readonly (string, string) Supa = ("X-Supa-Key", "fixture-supa-key");
    private static readonly (string, string) Agent = ("X-Agent37-Key", "fixture-agent37");
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Native = """{"future_option":{"values":[false,null,9007199254740993]},"model":"wrong","stream":false,"authorization":"wrong"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_discovery_uses_live_and_static_catalogs(bool envelope)
    {
        const string items = """[{"id":"org/Sea","owned_by":"AI Singapore","context_length":32768,"pricing":{"input":0.000001,"output":"0.000002"}}]""";
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.sea-lion.ai", "/v1/models"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Sea.Item2, request.Headers["Authorization"]);
            return FixtureHost.Json(envelope ? "{\"data\":" + items + "}" : items);
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Sea, Supa);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        var sea = models["sealion/org/Sea"]!;
        Assert.Equal("language", (string?)sea["type"]);
        Assert.Equal(32768, (int?)sea["context_window"]);
        Assert.NotNull(sea["pricing"]?["input"]);
        Assert.Contains("supa/qwen/qwen3.7-max", models.Keys);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("sealion", Chat, false)]
    [InlineData("sealion", Responses, true)]
    [InlineData("sealion", Messages, false)]
    [InlineData("sealion", Web, true)]
    [InlineData("supa", Chat, true)]
    [InlineData("supa", Responses, false)]
    [InlineData("supa", Messages, true)]
    [InlineData("supa", Web, true)]
    public async Task Compatible_chat_uses_native_endpoints_and_preserves_wire_metadata(string provider, string route, bool stream)
    {
        var sea = provider == "sealion";
        var credential = sea ? Sea : Supa;
        await using var host = await Start(request =>
        {
            Assert.Equal(sea ? ("api.sea-lion.ai", Chat) : ("api.supa.works", "/openai" + Chat), (request.Host, request.Path));
            Assert.Equal("Bearer " + credential.Item2, request.Headers["Authorization"]);
            Assert.Single(request.Headers.Keys, key => key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("org/Test", (string?)request.Body!["model"]);
            Assert.Null(request.Body[provider]);
            Assert.Null(request.Body["authorization"]);
            Assert.Equal("[false,null,9007199254740993]", request.Body["future_option"]?["values"]?.ToJsonString());
            Assert.Equal(stream, request.Stream);
            return FixtureHost.Reply(request with { Path = Chat });
        });
        using var response = await host.PostAsync(route, TextRequest(provider + "/org/Test", route, stream, provider, Native), credential, sea ? Supa : Sea);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/embeddings")]
    [InlineData("/api/embeddings")]
    public async Task Sea_lion_forwards_embeddings_and_retains_raw_embedding_metadata_where_supported(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.sea-lion.ai", "/v1/embeddings"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Sea.Item2, request.Headers["Authorization"]);
            Assert.Equal("encoder", (string?)request.Body!["model"]);
            Assert.Equal("[false,null,9007199254740993]", request.Body["future_option"]?["values"]?.ToJsonString());
            return FixtureHost.Json("""{"object":"list","model":"encoder","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":[null,false,9007199254740993]}""");
        });
        var body = new JsonObject { ["model"] = "sealion/encoder" };
        if (route == "/v1/embeddings")
        {
            body["input"] = "hello";
            body["sealion"] = JsonNode.Parse(Native);
        }
        else
        {
            body["values"] = new JsonArray("hello");
            body["providerOptions"] = new JsonObject { ["sealion"] = JsonNode.Parse(Native) };
        }
        using var response = await host.PostAsync(route, body.ToJsonString(), Sea);
        var output = await Json(response);
        if (route == "/v1/embeddings") Assert.Equal(0.5, (double?)output["data"]?[0]?["embedding"]?[0]);
        else
        {
            Assert.Equal(0.5, (double?)output["embeddings"]?[0]?[0]);
            Assert.Equal("[null,false,9007199254740993]", output["response"]?["body"]?["trace"]?.ToJsonString());
        }
    }

    [Fact]
    public async Task Agent37_discovers_instances_and_harness_models_with_separate_auth()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "api.agent37.com")
            {
                Assert.Equal("/v1/instances", request.Path);
                Assert.Equal("Bearer " + Agent.Item2, request.Headers["Authorization"]);
                Assert.False(request.Headers.ContainsKey("X-Agent37-Key"));
                return FixtureHost.Json("""{"data":[{"id":"team-1","name":"Team"},{"id":"other.invalid"}]}""");
            }
            Assert.Equal("team-1.agent37.app", request.Host);
            Assert.Equal(Agent.Item2, request.Headers["X-Agent37-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return request.Path == "/v1/models?agent=codex"
                ? FixtureHost.Json("""{"data":[{"id":"vendor/model","label":"Model"}]}""") : new(HttpStatusCode.NotFound);
        });
        using var response = await host.GetAsync("/v1/models", Agent);
        var ids = (await Json(response))["data"]!.AsArray().Select(model => (string)model!["id"]!).Order().ToArray();
        Assert.Equal(new[] { "agent37/team-1", "agent37/team-1/codex/vendor/model" }, ids);
        Assert.Equal(7, host.Requests.Count);
    }

    [Fact]
    public async Task Agent37_uploads_inline_files_and_replays_the_session_receipt()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("team-1.agent37.app", request.Host);
            Assert.Equal(Agent.Item2, request.Headers["X-Agent37-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            if (request.Path.StartsWith("/v1/files/content?", StringComparison.Ordinal))
            {
                Assert.Contains("report.txt", request.Path);
                Assert.Contains("overwrite=false", request.Path);
                Assert.Equal("contents", request.RawBody);
                return FixtureHost.Json("""{"path":"/workspace/report.txt"}""");
            }
            Assert.Equal(Responses, request.Path);
            Assert.Equal("vendor/model", (string?)request.Body!["model"]);
            Assert.Equal("codex", (string?)request.Body["agent"]);
            var input = (string?)request.Body["input"];
            if (input == "start")
            {
                Assert.Equal("/workspace/report.txt", (string?)request.Body["files"]?[0]);
                Assert.Equal("[false,null,9007199254740993]", request.Body["future_option"]?["values"]?.ToJsonString());
                Assert.Equal("high", (string?)request.Body["reasoning_effort"]);
                Assert.Null(request.Body["x-agent37-key"]);
            }
            else
            {
                Assert.Equal("continue", input);
                Assert.Equal("session-1", (string?)request.Body["session_id"]);
                Assert.Null(request.Body["files"]);
            }
            return FixtureHost.Json("""{"id":"resp_37","session_id":"session-1","output_text":"hello","status":"completed","trace":[0,null,9007199254740993],"apiKey":"fixture-agent37","usage":{"input_tokens":2,"output_tokens":3}}""");
        });
        using var start = await host.PostAsync(Responses, """
            {"model":"agent37/team-1/codex/vendor/model","input":[{"role":"user","content":[{"type":"input_text","text":"start"},
             {"type":"input_file","filename":"report.txt","file_data":"data:text/plain;base64,Y29udGVudHM="}]}],
             "providerOptions":{"agent37":{"model":"wrong","agent":"wrong","files":["wrong"],"x-agent37-key":"wrong",
             "reasoningEffort":"high","future_option":{"values":[false,null,9007199254740993]}}}}
            """, Agent);
        var result = await Json(start);
        var receipt = Assert.Single(result["output"]!.AsArray(), item => (string?)item?["type"] == "mcp_call")!;
        Assert.Equal("create_agent37_session", (string?)receipt["name"]);
        Assert.Equal(5, (int?)result["usage"]?["total_tokens"]);
        var metadata = result["providerMetadata"]!["agent37"]!;
        Assert.Equal("[0,null,9007199254740993]", metadata["raw"]?["trace"]?.ToJsonString());
        Assert.DoesNotContain(Agent.Item2, result.ToJsonString());

        var next = new JsonObject { ["model"] = "agent37/team-1/codex/vendor/model", ["input"] = new JsonArray(receipt.DeepClone(),
            new JsonObject { ["role"] = "user", ["content"] = "continue" }) };
        using var followup = await host.PostAsync(Responses, next.ToJsonString(), Agent);
        Assert.Equal("completed", (string?)(await Json(followup))["status"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Web)]
    public async Task Agent37_accepts_inline_images_via_each_chat_adapter(string route)
    {
        await using var host = await Start(request =>
        {
            if (request.Method == "PUT")
            {
                Assert.Contains("attachment.png", request.Path);
                Assert.Equal("contents", request.RawBody);
                return FixtureHost.Json("""{"path":"/workspace/attachment.png"}""");
            }
            Assert.Equal("/workspace/attachment.png", (string?)request.Body?["files"]?[0]);
            Assert.Equal("hello", (string?)request.Body?["input"]);
            return request.Stream ? FixtureHost.Sse("""{"type":"response.completed","session_id":"session-1","output_text":"agent answer"}""")
                : FixtureHost.Json("""{"session_id":"session-1","output_text":"agent answer"}""");
        });
        var payload = route switch
        {
            Chat => """{"model":"agent37/team-1","messages":[{"role":"user","content":[{"type":"text","text":"hello"},{"type":"image_url","image_url":{"url":"data:image/png;base64,Y29udGVudHM="}}]}]}""",
            Messages => """{"model":"agent37/team-1","max_tokens":64,"messages":[{"role":"user","content":[{"type":"text","text":"hello"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"Y29udGVudHM="}}]}]}""",
            _ => """{"model":"agent37/team-1","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"hello"},{"type":"file","mediaType":"image/png","filename":"attachment.png","url":"data:image/png;base64,Y29udGVudHM="}]}]}"""
        };
        using var response = await host.PostAsync(route, payload, Agent);
        Assert.Contains("agent answer", await GatewayTests.Success(response));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Web)]
    public async Task Agent37_streams_text_reasoning_and_provider_events_over_existing_routes(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("team-1.agent37.app", Responses), (request.Host, request.Path));
            Assert.Equal("hello", (string?)request.Body!["input"]);
            Assert.True(request.Stream);
            Assert.Equal("safe", (string?)request.Body["mode"]);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                event: response.created
                data: {"id":"resp_37","session_id":"session-1","configuration":[0,null]}

                event: response.reasoning.delta
                data: {"text":"planning"}

                event: response.tool_call.started
                data: {"tool":"lookup","input":{"id":1}}

                event: response.tool_call.completed
                data: {"tool":"lookup","result":{"found":true}}

                event: response.output_text.delta
                data: {"text":"agent answer"}

                event: response.completed
                data: {"usage":{"input_tokens":2,"output_tokens":3},"future_trace":[false,null,9007199254740993]}


                """, Encoding.UTF8, "text/event-stream") };
        });
        using var response = await host.PostAsync(route, TextRequest("agent37/team-1", route, true, "agent37", """{"mode":"safe"}"""), Agent);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent answer", wire);
        Assert.Contains("planning", wire);
        Assert.Contains("future_trace", wire);
        if (route != Chat) Assert.Contains("create_agent37_session", wire);
        if (route is Responses or Web) Assert.Contains("lookup", wire);
    }

    [Theory]
    [InlineData("""{"model":"agent37/bad.example.com","input":"hello"}""")]
    [InlineData("""{"model":"agent37/team-1","input":[{"role":"user","content":[{"type":"input_text","text":"hello"},{"type":"input_file","file_url":"https://example.com/file"}]}]}""")]
    public async Task Agent37_rejects_invalid_routes_and_non_inline_attachments_before_network(string payload)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream request expected."));
        using var response = await host.PostAsync(Responses, payload, Agent);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    private static string TextRequest(string model, string route, bool stream, string provider, string native)
    {
        var input = route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":64,"messages":[{"role":"user","content":"hello"}]}""",
            Web => """{"messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        };
        var body = JsonNode.Parse(input)!.AsObject();
        body["model"] = model;
        body["stream"] = stream;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(native) };
        else body[provider] = JsonNode.Parse(native);
        return body.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddSEALION().AddSUPA().AddAgent37(), additionalHttpClients: ["sealion", "supa", "agent37"]);

    private static async Task<JsonObject> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!.AsObject();
}
