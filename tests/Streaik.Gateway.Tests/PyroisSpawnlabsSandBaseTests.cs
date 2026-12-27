using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class PyroisSpawnlabsSandBaseTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string PyroisModel = "pyrois/fixture", SpawnModel = "spawnlabs/researcher", SandAgent = "sandbase/agent/aw";
    private const string Sessions = "/api/v1/sessions", SpawnPoll = Sessions + "/s42/poll", SandSession = "/v1/sessions/sand-session";
    private const string SandEvents = SandSession + "/events";
    private const string Waiting = """{"status":"waiting_for_answer","waiting_for_answer":{"tool_use_id":"question_42","question":{"question":"Which region?","schema":{"extra":[null,true]}}}}""";
    private const string SpawnDone = """{"status":"completed","last_assistant_message":"Research done","future":{"value":[false,7]}}""";
    private static readonly (string, string) PyroisKey = ("X-Pyrois-Key", "pyrois-fixture");
    private static readonly (string, string) SpawnKey = ("X-Spawnlabs-Key", "spawnlabs-fixture");
    private static readonly (string, string) SandKey = ("X-Sandbase-Key", "sandbase-fixture");

    [Fact]
    public async Task Discovery_lists_native_model_ids_and_agent_definitions()
    {
        await using var host = await Start(Discovery);
        using var response = await host.GetAsync("/v1/models", PyroisKey, SpawnKey, SandKey);
        var wire = await Success(response);
        Assert.Contains("pyrois/qwen3-coder-30b-a3b-instruct", wire);
        foreach (var model in new[] { "base", "pitch_deck", "presentation", "researcher", "outreach" }) Assert.Contains("spawnlabs/" + model, wire);
        foreach (var model in new[] { "vendor/chat", "draw", "voice", "movie", "agent/aw" }) Assert.Contains("sandbase/" + model, wire);
        Assert.DoesNotContain("sandbase/agent/archived", wire);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Web, true)]
    public async Task Pyrois_translates_existing_routes_and_passes_native_fields(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(("work.pyrois.run", Chat), (call.Host, call.Path));
            Assert.Equal("Bearer pyrois-fixture", call.Headers["Authorization"]);
            Assert.False(call.Headers.ContainsKey("X-Pyrois-Endpoint"));
            Assert.Equal("fixture", (string?)call.Body!["model"]);
            Assert.Equal(JsonNode.Parse("""{"flags":[false,null,2]}""")!.ToJsonString(), call.Body["vendor_extension"]!.ToJsonString());
            Assert.Null(call.Body["pyrois"]);
            return ChatReply(call);
        });
        var request = Request(route, PyroisModel, stream);
        var options = JsonNode.Parse("""{"vendor_extension":{"flags":[false,null,2]}}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { ["pyrois"] = options };
        else request["pyrois"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), PyroisKey, ("X-Pyrois-Endpoint", "https://work.pyrois.run/v1"));
        var wire = await Success(response);
        Assert.Contains("Native greeting", wire);
        Assert.Contains("future_output", wire);
    }

    [Theory]
    [InlineData("https://pyrois.run/")]
    [InlineData("https://work.pyrois.run.example.org/v1")]
    [InlineData("http://work.pyrois.run/")]
    [InlineData("https://work.pyrois.run/v1?x=y")]
    [InlineData(null)]
    public async Task Pyrois_rejects_bad_or_missing_workload_settings_before_sending_credentials(string? endpoint)
    {
        await using var host = await Start(ChatReply);
        using var response = await host.PostAsync(Chat, Request(Chat, PyroisModel, false).ToJsonString(),
            endpoint is null ? [PyroisKey] : [PyroisKey, ("X-Pyrois-Endpoint", endpoint)]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Pyrois_keeps_parallel_header_auth_requests_isolated_and_managed_hosts_ignore_the_header()
    {
        var body = Request(Chat, PyroisModel, false).ToJsonString();
        await using var host = await Start(ChatReply);
        var responses = await Task.WhenAll(host.PostAsync(Chat, body, PyroisKey, ("X-Pyrois-Endpoint", "https://first.pyrois.run")),
            host.PostAsync(Chat, body, (PyroisKey.Item1, "another-fixture"), ("X-Pyrois-Endpoint", "https://second.pyrois.run/")));
        foreach (var response in responses) using (response) await Success(response);
        Assert.Equal("Bearer pyrois-fixture", Assert.Single(host.Requests, r => r.Host == "first.pyrois.run").Headers["Authorization"]);
        Assert.Equal("Bearer another-fixture", Assert.Single(host.Requests, r => r.Host == "second.pyrois.run").Headers["Authorization"]);
        await using var managed = await Start(ChatReply, headerAuth: false);
        using var managedResponse = await managed.PostAsync(Chat, body, ("X-Pyrois-Endpoint", "https://ignored.pyrois.run"));
        await Success(managedResponse);
        var outbound = Assert.Single(managed.Requests);
        Assert.Equal(("managed.pyrois.run", "Bearer managed-fixture"), (outbound.Host, outbound.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task Spawnlabs_surfaces_upstream_elicitation_and_native_receipts(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("spawnlabs-fixture", call.Headers["X-API-Key"]);
            Assert.False(call.Headers.ContainsKey("Authorization"));
            return call.Path == Sessions ? SpawnCreate(call) : call.Path == SpawnPoll ? FixtureHost.Json(Waiting) : throw new InvalidOperationException(call.Path);
        });
        var request = Request(route, SpawnModel, stream);
        request["spawnlabs"] = JsonNode.Parse("""{"body":{"custom":{"values":[null,4]}}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), SpawnKey);
        var wire = await Success(response);
        Assert.Contains("ai_input_required", wire);
        Assert.Contains("answers_json", wire);
        Assert.Contains("Which region?", wire);
        Assert.Contains("spawnlabs_session", wire);
        Assert.Contains("s42", wire);
        Assert.DoesNotContain("spawnlabs-fixture", wire);
        Assert.Equal(4, (int?)host.Requests.First().Body!["custom"]!["values"]![1]);
    }

    [Fact]
    public async Task Spawnlabs_resumes_from_a_web_receipt_and_submits_only_the_matching_form_answer()
    {
        var answered = false;
        await using var host = await Start(call => call.Path switch
        {
            Sessions => SpawnCreate(call),
            SpawnPoll => FixtureHost.Json(answered ? SpawnDone : Waiting),
            Sessions + "/s42/answer" => Answer(call),
            _ => throw new InvalidOperationException(call.Path)
        });
        var request = Request(Web, SpawnModel, true);
        using var initial = await host.PostAsync(Web, request.ToJsonString(), SpawnKey);
        var parts = StreamParts(await Success(initial));
        var form = Assert.Single(parts, p => (string?)p["toolName"] == "ai_input_required" && (string?)p["type"] == "tool-input-available");
        var receiptCall = Assert.Single(parts, p => (string?)p["toolName"] == "spawnlabs_session" && (string?)p["type"] == "tool-input-available");
        var receipt = Assert.Single(parts, p => (string?)p["toolCallId"] == (string?)receiptCall["toolCallId"] && (string?)p["type"] == "tool-output-available");
        var approval = Assert.Single(parts, p => (string?)p["type"] == "tool-approval-request");
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            Tool(receiptCall, receipt["output"]!.DeepClone(), true), Tool(form,
                JsonNode.Parse("""{"action":"accept","content":{"answers_json":"{\"region\":\"EU\"}"}}""")!, false,
                new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true })) });
        using var continued = await host.PostAsync(Web, request.ToJsonString(), SpawnKey);
        var wire = await Success(continued);
        Assert.Contains("Research done", wire);
        Assert.Contains("future", wire);
        Assert.Single(host.Requests, r => r.Path == Sessions);
        Assert.Single(host.Requests, r => r.Path.EndsWith("/answer", StringComparison.Ordinal));

        HttpResponseMessage Answer(FixtureHost.UpstreamRequest call)
        {
            Assert.Equal("question_42", (string?)call.Body!["tool_use_id"]);
            Assert.Equal("EU", (string?)call.Body["answers"]!["region"]);
            answered = true;
            return FixtureHost.Json("""{"accepted":true}""");
        }
    }

    [Fact]
    public async Task Spawnlabs_poll_only_does_not_repeat_a_non_idempotent_turn()
    {
        await using var host = await Start(call => call.Path == SpawnPoll && call.Method == "GET" ? FixtureHost.Json(SpawnDone)
            : throw new InvalidOperationException($"Unexpected request: {call.Method} {call.Path}"));
        using var response = await host.PostAsync(Responses, """
            {"model":"spawnlabs/researcher","spawnlabs":{"session_id":"s42","pollOnly":true}}
            """, SpawnKey);
        var wire = await Success(response);
        Assert.Contains("Research done", wire);
        Assert.Contains("future", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task SandBase_runs_native_text_endpoints_with_scoped_options()
    {
        await using var host = await Start(call =>
        {
            if (call.Path == "/v1/models") return Discovery(call);
            Assert.Equal("Bearer sandbase-fixture", call.Headers["Authorization"]);
            Assert.Equal("vendor/chat", (string?)call.Body!["model"]);
            Assert.Equal(9, (int?)call.Body["native_flag"]!["number"]);
            Assert.Null(call.Body["sandbase"]);
            return call.Path == Chat ? ChatReply(call) : FixtureHost.Reply(call);
        });
        foreach (var route in new[] { Chat, Messages, Responses })
        {
            var request = Request(route, "sandbase/vendor/chat", false);
            request["sandbase"] = JsonNode.Parse("""{"native_flag":{"number":9}}""");
            using var response = await host.PostAsync(route, request.ToJsonString(), SandKey);
            await Success(response);
            Assert.Equal(route, host.Requests.Last().Path);
        }
    }

    [Theory]
    [InlineData(Responses, false, false)]
    [InlineData(Web, true, false)]
    [InlineData(Web, true, true)]
    [InlineData(Chat, true, false)]
    public async Task SandBase_keeps_agent_events_and_ignores_turns_before_the_new_user_marker(string route, bool stream, bool disconnect)
    {
        var events = new[] { """{"id":"old","type":"agent.message","content":"Old text"}""",
            """{"id":"user-now","type":"user.message"}""",
            """{"id":"use","type":"agent.mcp_tool_use","content":{"name":"provider_lookup","input":{"raw":7}}}""",
            """{"id":"result","type":"agent.mcp_tool_result","tool_use_id":"use","content":{"data":[3,true]}}""",
            """{"id":"out","type":"agent.message","content":[{"type":"text","text":"Current text"}],"tokens_out":5,"opaque":{"future":true}}""",
            """{"id":"done","type":"session.status_idle","tokens_in":2}""" };
        await using var host = await Start(call => call.Path switch
        {
            "/v1/sessions" => FixtureHost.Json("""{"id":"sand-session","agent_id":"aw"}"""),
            SandSession => FixtureHost.Json("""{"id":"sand-session","agent_id":"aw","state":{"opaque":9}}"""),
            SandEvents when call.Method == "POST" => FixtureHost.Json("""{"data":[{"id":"user-now"}]}"""),
            SandEvents + "?limit=100" => FixtureHost.Json("{\"data\":[" + string.Join(',', events) + "]}"),
            SandEvents + "/stream" => FixtureHost.Sse(disconnect ? events[..^1] : events),
            _ => Discovery(call)
        });
        var request = Request(route, SandAgent, stream);
        if (route == Web) request["providerMetadata"] = JsonNode.Parse("""{"sandbase":{"title":"native title","feature":{"flags":[true]}}}""");
        else request["sandbase"] = JsonNode.Parse("""{"title":"native title","feature":{"flags":[true]}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), SandKey);
        var wire = await Success(response);
        foreach (var expected in new[] { "Current text", "provider_lookup", "sand-session", "opaque" }) Assert.Contains(expected, wire);
        Assert.DoesNotContain("Old text", wire);
        Assert.True((bool?)host.Requests.First(r => r.Path == "/v1/sessions").Body!["feature"]!["flags"]![0]);
        Assert.Equal(stream, host.Requests.Any(r => r.Path == SandEvents + "/stream"));
        Assert.Equal(!stream || disconnect, host.Requests.Any(r => r.Path == SandEvents + "?limit=100"));
        if (route == Web) Assert.Single(StreamParts(wire), p => (string?)p["type"] == "text-delta" && (string?)p["delta"] == "Current text");
    }

    [Fact]
    public async Task SandBase_media_preserves_native_options_polls_and_delivers_without_forwarding_credentials()
    {
        var polls = 0;
        await using var host = await Start(call => call.Path switch
        {
            "/v1/run" when (string?)call.Body!["model"] == "draw" => FixtureHost.Json("""{"id":"image-job","status":"completed","outputs":[{"image_url":"https://media.example.net/out.png?sig=private"}],"future":{"list":[null,2]}}"""),
            "/v1/run" when (string?)call.Body!["model"] == "voice" => FixtureHost.Json("""{"id":"speech-job","status":"completed","outputs":{"audio":"data:audio/wav;base64,AQID"},"future":{"list":[null,2]}}"""),
            "/v1/run" => FixtureHost.Json("""{"id":"video-job","status":"pending"}"""),
            "/v1/run/video-job" => FixtureHost.Json(++polls == 1 ? """{"id":"video-job","status":"running"}""" : """{"id":"video-job","status":"completed","outputs":[{"video_url":"data:video/mp4;base64,AQID"}]}"""),
            "/out.png?sig=private" => ImageAsset(call),
            _ => Discovery(call)
        });
        using var image = await host.PostAsync("/v1/images/edits", """{"model":"sandbase/draw","prompt":"change it","images":[{"image_url":"https://images.example.net/input.png"}],"sandbase":{"future":{"nested":[false,1]}}}""", SandKey);
        var imageWire = await Success(image);
        Assert.Contains("AQID", imageWire);
        Assert.Contains("future", imageWire);
        Assert.DoesNotContain("sig=private", imageWire);
        Assert.Equal("https://images.example.net/input.png", (string?)host.Requests.First(r => r.Path == "/v1/run").Body!["image"]);
        using var speech = await host.PostAsync("/api/speech", """{"model":"sandbase/voice","text":"hello","outputFormat":"wav","providerOptions":{"sandbase":{"language_code":"en"}}}""", SandKey);
        var speechWire = await Success(speech);
        Assert.Contains("AQID", speechWire);
        Assert.Contains("future", speechWire);
        using var started = await host.PostAsync("/api/videos", """{"model":"sandbase/movie","prompt":"animate","providerOptions":{"sandbase":{"first_frame":"asset://first-42","future":[null,true]}}}""", SandKey);
        var operation = (string?)JsonNode.Parse(await Success(started))!["operation"];
        using var pending = await host.GetAsync("/api/videos/" + operation, SandKey);
        Assert.Contains("running", await Success(pending));
        using var done = await host.GetAsync("/api/videos/" + operation, SandKey);
        Assert.Contains("AQID", await Success(done));
    }

    private static HttpResponseMessage Discovery(FixtureHost.UpstreamRequest call) => call.Path switch
    {
        "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/chat"},{"id":"draw","capability_tags":["image-generation"]},{"id":"voice","capability_tags":["text-to-speech"]},{"id":"movie","capability_tags":["video-generation"]}]}"""),
        "/v1/agents?limit=100" => FixtureHost.Json("""{"data":[{"id":"aw","name":"Agent Work"},{"id":"archived","archived_at":"2024-01-01"}]}"""),
        _ => throw new InvalidOperationException($"Unexpected upstream route {call.Method} {call.Path}")
    };

    private static HttpResponseMessage ChatReply(FixtureHost.UpstreamRequest request) => (bool?)request.Body?["stream"] == true
        ? FixtureHost.Sse("""{"id":"chat1","object":"chat.completion.chunk","created":42,"model":"fixture","choices":[{"index":0,"delta":{"role":"assistant","content":"Native greeting","future_output":{"x":7}},"finish_reason":null}]}""",
            """{"id":"chat1","object":"chat.completion.chunk","created":42,"model":"fixture","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
        : FixtureHost.Json("""{"id":"chat1","object":"chat.completion","created":42,"model":"fixture","choices":[{"index":0,"message":{"role":"assistant","content":"Native greeting","future_output":{"x":7}},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""");

    private static HttpResponseMessage SpawnCreate(FixtureHost.UpstreamRequest call)
    {
        Assert.Equal("researcher", (string?)call.Body!["definition"]);
        Assert.Equal("hello", (string?)call.Body["prompt"]);
        return FixtureHost.Json("""{"session_id":"s42","metadata":{"unknown":[null,true]},"api_key":"spawnlabs-fixture"}""");
    }

    private static HttpResponseMessage ImageAsset(FixtureHost.UpstreamRequest call)
    {
        Assert.False(call.Headers.ContainsKey("Authorization"));
        Assert.False(call.Headers.ContainsKey("X-Sandbase-Key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };
    }

    private static JsonObject Request(string route, string model, bool stream)
    {
        var body = route switch
        {
            Responses => """{"input":"hello"}""",
            Web => """{"messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        };
        var request = JsonNode.Parse(body)!.AsObject();
        request["model"] = model;
        if (route != Web) request["stream"] = stream;
        if (route == Messages) request["max_tokens"] = 128;
        return request;
    }

    private static JsonObject Tool(JsonNode call, JsonNode output, bool provider, JsonObject? approval = null) => new()
    {
        ["type"] = "dynamic-tool", ["toolName"] = call["toolName"]!.DeepClone(), ["toolCallId"] = call["toolCallId"]!.DeepClone(),
        ["state"] = "output-available", ["input"] = call["input"]?.DeepClone(), ["providerExecuted"] = provider, ["output"] = output,
        ["approval"] = approval
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool headerAuth = true)
        => FixtureHost.StartAsync(reply, configure: services => services.AddPyrois().AddSpawnlabs().AddSandBase().AddStreaikReferences(),
            additionalHttpClients: ["pyrois", "spawnlabs", "sandbase", "sandbase-assets"], fixtureProviderSettings: false, headerAuth: headerAuth,
            configureHost: builder => { builder.Configuration["Providers:pyrois:Endpoint"] = "https://managed.pyrois.run/v1/";
                builder.Configuration["Providers:pyrois:ApiKey"] = "managed-fixture"; });
}
