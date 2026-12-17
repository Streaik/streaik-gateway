using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class ParticleLutheosSundayPyjamasTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Sunday = "sundaypyjamas", SimpleModel = "sundaypyjamas/llama-3.3-70b-versatile", AgentModel = "sundaypyjamas/agent-1";
    private const string Agents = "/api/v1/managed-agents/agents", Agent = Agents + "/agent-1", Session = "/api/v1/managed-agents/sessions/session-1";
    private const string NativeValues = "[false,null,{\"revision\":3}]";

    [Fact]
    public async Task Model_discovery_is_authenticated_and_preserves_native_ids()
    {
        await using var host = await Start(request => request.Path switch
        {
            Agents => FixtureHost.Json("""{"agents":[{"id":"agent-1","name":"Assistant","businessUseCase":"Support"}]}"""),
            _ => FixtureHost.Reply(request)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("particle/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("particle"), Key("lutheos"), Key(Sunday));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("fixture", (string?)models["particle/vendor/Model"]!["owned_by"]);
        Assert.Equal("fixture", (string?)models["lutheos/vendor/Model"]!["owned_by"]);
        Assert.Equal("language", (string?)models["particle/vendor/Model"]!["type"]);
        Assert.Equal("language", (string?)models["lutheos/vendor/Model"]!["type"]);
        Assert.Equal("language", (string?)models[SimpleModel]!["type"]);
        Assert.Equal("Support", (string?)models[AgentModel]!["description"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal("Bearer fixture-particle", host.Requests.Single(x => x.Host == "api.particle.ai").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-lutheos", host.Requests.Single(x => x.Host == "lutheos.com").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-sundaypyjamas", host.Requests.Single(x => x.Host == "suite.sundaypyjamas.com").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("particle", Chat, false)]
    [InlineData("particle", Chat, true)]
    [InlineData("particle", Responses, true)]
    [InlineData("particle", Messages, false)]
    [InlineData("particle", Web, true)]
    [InlineData("lutheos", Chat, true)]
    [InlineData("lutheos", Responses, false)]
    [InlineData("lutheos", Messages, false)]
    [InlineData("lutheos", Messages, true)]
    [InlineData("lutheos", Web, true)]
    public async Task Compatible_providers_use_native_routes_and_pass_through_options(string provider, string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"future":{{NativeValues}},"model":"wrong","stream":{{(stream ? "false" : "true")}},"authorization":"wrong","messages":[]}""")!;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), GatewayTests.AnthropicVersion, ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var sent = Assert.Single(host.Requests);
        var nativeMessages = provider == "lutheos" && route == Messages;
        Assert.Equal(nativeMessages ? Messages : Chat, sent.Path);
        Assert.Equal("Bearer fixture-" + provider, sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.Single(sent.Body["messages"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeValues), sent.Body["future"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        if (route == Chat || nativeMessages) Assert.Contains(stream && nativeMessages ? "future_content" : "future_response", wire);
        if (nativeMessages) Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Sunday_chat_bridges_raw_text_and_preserves_native_options(string route, bool stream)
    {
        await using var host = await Start(_ => TextStream("raw text, not SSE"));
        var body = GatewayTests.Request(route, SimpleModel, stream);
        var options = JsonNode.Parse($$"""{"future":{{NativeValues}},"model":"agent-1","stream":false,"authorization":"wrong"}""")!;
        if (route == Web) body["providerMetadata"] = new JsonObject { [Sunday] = options };
        else body[Sunday] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(Sunday), GatewayTests.AnthropicVersion);
        Assert.Contains("raw text, not SSE", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/chat", sent.Path);
        Assert.Equal("llama-3.3-70b-versatile", (string?)sent.Body!["model"]);
        Assert.Equal("hello", (string?)sent.Body["messages"]![0]!["content"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeValues), sent.Body["future"]));
        Assert.Null(sent.Body["stream"]);
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task Sunday_assist_preserves_session_options_and_resumes_from_a_vercel_receipt()
    {
        const string initial = """{"id":"old","type":"message","role":"assistant","content":"old answer"}""";
        const string followup = """{"id":"new","type":"message","role":"assistant","content":"new answer","future":[1,null]}""";
        var timelineReads = 0;
        await using var host = await Start(request => request.Path switch
        {
            Agent + "/sessions" => FixtureHost.Json("""{"session":{"id":"session-1"},"trace":{"flag":false},"api_key":"hidden"}"""),
            Session + "/messages" => TextStream("event: activity\nid: frame-1\ndata: {\"future\":[1,null],\"authorization\":\"hidden\"}\n\n"),
            Session + "/events" when Interlocked.Increment(ref timelineReads) == 3 => FixtureHost.Json($$"""{"events":[{{initial}},{{followup}}]}"""),
            Session + "/events" => FixtureHost.Json($$"""{"events":[{{initial}}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });

        var body = GatewayTests.Request(Web, AgentModel, true);
        body["providerMetadata"] = JsonNode.Parse("""
            {"sundaypyjamas":{"session":{"context":{"nested":[false,null]},"authorization":"wrong"},"future":[1,null]}}
            """);
        using var first = await host.PostAsync(Web, body.ToJsonString(), Key(Sunday));
        var firstWire = await GatewayTests.Success(first);
        Assert.Contains("old answer", firstWire);
        Assert.Contains("frame-1", firstWire);
        Assert.DoesNotContain("hidden", firstWire);
        var receipt = GatewayTests.StreamParts(firstWire).Single(item => (string?)item["type"] == "tool-output-available");
        Assert.True((bool?)receipt["providerExecuted"]);
        Assert.Contains("session-1", receipt["output"]!.ToJsonString());
        var created = host.Requests.Single(x => x.Path == Agent + "/sessions");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[false,null]"), created.Body?["context"]?["nested"]), created.RawBody);
        Assert.Null(created.Body!["authorization"]);
        var sent = host.Requests.Single(x => x.Path == Session + "/messages");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[1,null]"), sent.Body!["future"]));
        Assert.Null(sent.Body["session"]);

        body.Remove("providerMetadata");
        body["messages"]!.AsArray().Add(new JsonObject
        {
            ["role"] = "assistant", ["id"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = "sundaypyjamas_session", ["state"] = "output-available", ["providerExecuted"] = true,
                ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone(),
                ["resultProviderMetadata"] = receipt["providerMetadata"]?.DeepClone()
            })
        });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","id":"user_2","parts":[{"type":"text","text":"follow up"}]}"""));
        using var resumed = await host.PostAsync(Web, body.ToJsonString(), Key(Sunday));
        var resumedWire = await GatewayTests.Success(resumed);
        var resumedDeltas = GatewayTests.StreamParts(resumedWire).Where(item => (string?)item["type"] == "text-delta");
        Assert.Equal("new answer", (string?)Assert.Single(resumedDeltas)["delta"]);
        Assert.Single(host.Requests, x => x.Path == Agent + "/sessions");
        Assert.Equal(new[] { "POST", "POST", "GET", "GET", "POST", "GET" }, host.Requests.Select(request => request.Method));
        Assert.Equal("follow up", (string?)host.Requests.Last(x => x.Path == Session + "/messages").Body!["message"]);

        body["model"] = "sundaypyjamas/another-agent";
        using var rejected = await host.PostAsync(Web, body.ToJsonString(), Key(Sunday));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(6, host.Requests.Count);
    }

    [Fact]
    public async Task Sunday_assist_reports_sse_errors_with_safe_native_details()
    {
        await using var host = await Start(request => request.Path switch
        {
            Agent + "/sessions" => FixtureHost.Json("""{"session":{"id":"session-1"}}"""),
            Session + "/messages" => TextStream("event: error\nid: failed-frame\ndata: {\"code\":\"agent_unavailable\",\"secret\":\"hidden\"}\n\n"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, GatewayTests.Request(Responses, AgentModel, true).ToJsonString(), Key(Sunday));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.failed", wire);
        Assert.Contains("failed-frame", wire);
        Assert.Contains("agent_unavailable", wire);
        Assert.DoesNotContain("hidden", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    public async Task Sunday_polls_explicit_autonomous_runs_and_keeps_result_metadata(string status)
    {
        await using var host = await Start(request => request.Path switch
        {
            Agent + "/runs" => FixtureHost.Json("""{"sessionId":"session-1","runId":"run-1","trace":true}"""),
            Agent + "/runs/run-1" => FixtureHost.Json($$"""{"run":{"status":"{{status}}","result":{{NativeValues}} } }"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"sundaypyjamas/agent-1","input":"use fallback","sundaypyjamas":{"mode":"autonomous","task":"native task","sessionId":"session-1","future":{"x":1}}}
            """, Key(Sunday));
        var body = await Body(response);
        Assert.Equal(status, (string?)body["status"]);
        var meta = body["providerMetadata"]![Sunday]!;
        Assert.True((bool?)meta["created"]!["trace"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeValues), meta["run"]!["run"]!["result"]));
        var sent = host.Requests.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal("native task", (string?)sent[0].Body!["task"]);
        Assert.Equal("session-1", (string?)sent[0].Body!["sessionId"]);
        Assert.Equal(1, (int?)sent[0].Body!["future"]!["x"]);
        Assert.Null(sent[0].Body!["mode"]);
        Assert.Equal("GET", sent[1].Method);
        if (status == "completed") Assert.Contains(body["output"]!.AsArray(), item => (string?)item?["name"] == "sundaypyjamas_session");
        else Assert.Equal("sundaypyjamas_turn_failed", (string?)body["error"]!["code"]);
    }

    [Fact]
    public async Task Cancelling_a_sunday_request_stops_run_polling()
    {
        var initialPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Path == Agent + "/runs") return FixtureHost.Json("""{"sessionId":"session-1","runId":"run-1"}""");
            Assert.Equal(Agent + "/runs/run-1", request.Path);
            initialPoll.TrySetResult();
            return FixtureHost.Json("""{"run":{"status":"pending"}}""");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses)
        {
            Content = new StringContent("""{"model":"sundaypyjamas/agent-1","input":"go","sundaypyjamas":{"mode":"autonomous"}}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Key(Sunday).Item1, Key(Sunday).Item2);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = host.Client.SendAsync(request, ct.Token);
        await initialPoll.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        Assert.Single(host.Requests, x => x.Method == "GET");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply) => FixtureHost.StartAsync(reply,
        configure: services => services.AddParticle().AddLutheos().AddSundayPyjamas(), additionalHttpClients: ["particle", "lutheos", Sunday]);

    private static (string, string) Key(string provider) => ("X-" + provider + "-Key", "fixture-" + provider);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage TextStream(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
}
