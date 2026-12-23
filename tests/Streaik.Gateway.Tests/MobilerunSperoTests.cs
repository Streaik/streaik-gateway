using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class MobilerunSperoTests
{
    private const string Agent = "c1c776ab-63ba-4436-860f-d7316614f178", Session = "60eefa01-e9e2-4c54-9861-d1e67069dfb7",
        Turn = "dccd5613-fa2d-425f-8761-a17062529de3", Model = "mobilerun/" + Agent, Chat = "/v1/assistant/chat/",
        HistoryPath = Chat + "sessions/" + Session + "/messages?limit=1", StreamPath = Chat + "stream?sessionId=" + Session;
    private const string Input = "\"toolCallId\":\"permission-1\",\"input\":{\"permissionID\":\"permission-1\",\"title\":\"Apply change\",\"params\":{\"name\":\"fixture\"}}";
    private const string Approval = "{\"type\":\"tool-input-available\",\"toolName\":\"hitl-approval\"," + Input + "}";
    private const string HistoryApproval = "{\"type\":\"tool-hitl-approval\",\"state\":\"input-available\"," + Input + "}";
    private const string Prefix = """{"type":"text-delta","id":"text-1","delta":"Before. "}""";
    private static readonly (string, string) Mobilerun = ("X-Mobilerun-Key", "fixture-mobilerun"), Spero = ("X-Spero-Key", "fixture-spero");

    [Fact]
    public async Task Hosted_discovery_lists_only_active_agents_with_the_callers_key()
    {
        await using var host = await StartMobilerun(request =>
        {
            Assert.Equal("/v1/agents", request.Path);
            Assert.Equal("Bearer " + Mobilerun.Item2, request.Headers["Authorization"]);
            return FixtureHost.Json($$$"""{"agents":[{"id":"{{{Agent}}}","status":"active","profile":{"displayName":"My agent"}},{"id":"{{{Turn}}}","status":"archived","profile":{"displayName":"Archived"}}]}""");
        });
        using var models = await host.GetAsync("/v1/models", Mobilerun);
        var wire = await GatewayTests.Success(models);
        Assert.Contains(Model, wire);
        Assert.Contains("My agent", wire);
        Assert.DoesNotContain("mobilerun/" + Turn, wire);
    }

    [Theory]
    [InlineData(true, "once")]
    [InlineData(false, "reject")]
    public async Task Hosted_approval_continues_same_turn_without_sending_or_replaying_text(bool approve, string answer)
    {
        var decided = false;
        await using var host = await StartMobilerun(request => request.Path switch
        {
            "/v1/agents/" + Agent + "/chat/sessions" => Create(),
            Chat + "message" => Send(request, Prefix, Approval),
            HistoryPath => History(!decided, decided ? """{"type":"text","text":"Before. After."}""" : HistoryApproval),
            Chat + "permission" => Decide(request),
            // A turn may finish after the decision but before the stream is reattached.
            StreamPath => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        var paused = await Initial(host);
        var pending = Assert.Single(paused["output"]!.AsArray(), row => (string?)row?["type"] == "mcp_approval_request")!;
        var replay = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(Receipt(paused).DeepClone(), pending.DeepClone(),
            new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = pending["id"]!.DeepClone(), ["approve"] = approve }),
            ["streaik_mcp_approvals"] = paused["metadata"]!["streaik_mcp_approvals"]!.DeepClone() };
        using var denied = await host.PostAsync("/v1/responses", replay.ToJsonString(), (Mobilerun.Item1, "another-key"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.False(decided);
        using var continued = await host.PostAsync("/v1/responses", replay.ToJsonString(), Mobilerun);
        var result = JsonNode.Parse(await GatewayTests.Success(continued))!;
        Assert.Equal("completed", (string?)result["status"]);
        var text = Assert.Single(result["output"]!.AsArray(), row => (string?)row?["type"] == "message");
        Assert.Equal("After.", (string?)text!["content"]![0]!["text"]);
        replay["input"]![0] = Receipt(result).DeepClone();
        using var duplicate = await host.PostAsync("/v1/responses", replay.ToJsonString(), Mobilerun);
        Assert.DoesNotContain("After.", await GatewayTests.Success(duplicate));
        Assert.Single(host.Requests, row => row.Path == Chat + "message");
        Assert.Single(host.Requests, row => row.Path == StreamPath);
        Assert.Single(host.Requests, row => row.Path == Chat + "permission");

        HttpResponseMessage Decide(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(Session, (string?)request.Body?["sessionId"]);
            Assert.Equal("permission-1", (string?)request.Body?["permissionId"]);
            Assert.Equal(answer, (string?)request.Body?["response"]);
            decided = true;
            return FixtureHost.Json("""{"ok":true}""");
        }
    }

    [Fact]
    public async Task Question_is_not_actionable_but_can_be_explicitly_aborted()
    {
        const string question = """{"type":"tool-input-available","toolName":"question","toolCallId":"q"}""";
        var aborted = false;
        await using var host = await StartMobilerun(request => request.Path switch
        {
            "/v1/agents/" + Agent + "/chat/sessions" => Create(),
            Chat + "message" => Send(request, question),
            HistoryPath => History(!aborted, """{"type":"tool-question","state":"input-available","toolCallId":"q"}""", "aborted"),
            Chat + "abort" => Abort(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        var paused = await Initial(host);
        Assert.Equal("incomplete", (string?)paused["status"]);
        Assert.Contains("question_unsupported", paused.ToJsonString());
        Assert.DoesNotContain("mcp_approval_request", paused.ToJsonString());
        Assert.False(aborted);
        var payload = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(Receipt(paused).DeepClone()),
            ["mobilerun"] = new JsonObject { ["session_action"] = "abort" } };
        using var stopped = await host.PostAsync("/v1/responses", payload.ToJsonString(), Mobilerun);
        Assert.Contains("aborted", await GatewayTests.Success(stopped));
        Assert.True(aborted);

        HttpResponseMessage Abort(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(Turn, (string?)request.Body?["expectedTurnId"]);
            Assert.Equal(Session, (string?)request.Body?["sessionId"]);
            aborted = true;
            return new(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task Api_chat_replays_approval_across_gateway_instances_without_duplicating_native_sse()
    {
        const string user = """{"role":"user","id":"u1","parts":[{"type":"text","text":"Start"}]}""";
        var protection = new EphemeralDataProtectionProvider();
        JsonArray saved;
        await using (var first = await StartMobilerun(request => request.Path switch
        {
            "/v1/agents/" + Agent + "/chat/sessions" => Create(),
            Chat + "message" => Send(request, Prefix, Approval),
            HistoryPath => History(true, HistoryApproval),
            _ => throw new InvalidOperationException(request.Path)
        }, protection))
        {
            using var paused = await first.PostAsync("/api/chat", $$"""{"id":"chat","model":"{{Model}}","messages":[{{user}}]}""", Mobilerun);
            var frames = GatewayTests.StreamParts(await GatewayTests.Success(paused)).ToArray();
            var receipt = frames.Last(frame => (string?)frame["type"] == "tool-input-available" && (string?)frame["toolName"] == "mobilerun_session");
            var checkpoint = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available" && JsonNode.DeepEquals(frame["toolCallId"], receipt["toolCallId"]));
            var approval = Assert.Single(frames, frame => (string?)frame["type"] == "tool-approval-request");
            var tool = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available" && JsonNode.DeepEquals(frame["toolCallId"], approval["toolCallId"]));
            saved = new(new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "mobilerun_session", ["providerExecuted"] = true,
                ["state"] = "output-available", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["output"] = checkpoint["output"]!.DeepClone() },
                new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "streaik_mcp_execution_approval", ["providerExecuted"] = true,
                    ["state"] = "approval-responded", ["toolCallId"] = approval["toolCallId"]!.DeepClone(), ["input"] = tool["input"]!.DeepClone(),
                    ["toolMetadata"] = tool["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["approved"] = true, ["id"] = approval["approvalId"]!.DeepClone() } });
        }

        var approved = false;
        await using var second = await StartMobilerun(request => request.Path switch
        {
            HistoryPath => History(!approved, approved ? """{"type":"text","text":"Before. After."}""" : HistoryApproval),
            Chat + "permission" => Approve(request),
            StreamPath => FixtureHost.Sse(Prefix, Approval, """{"type":"text-delta","id":"text-1","delta":"After."}""", """{"type":"finish"}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, protection);
        var assistant = new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = saved };
        using var resumed = await second.PostAsync("/api/chat", $$"""{"id":"chat","model":"{{Model}}","messages":[{{user}},{{assistant}}]}""", Mobilerun);
        var resumedFrames = GatewayTests.StreamParts(await GatewayTests.Success(resumed)).ToArray();
        Assert.True(approved);
        Assert.DoesNotContain(resumedFrames, frame => (string?)frame["type"] == "tool-approval-request");
        Assert.Equal("After.", (string?)Assert.Single(resumedFrames, frame => (string?)frame["type"] == "text-delta")["delta"]);
        Assert.DoesNotContain(second.Requests, request => request.Path == Chat + "message");

        HttpResponseMessage Approve(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("once", (string?)request.Body?["response"]);
            approved = true;
            return FixtureHost.Json("""{"ok":true}""");
        }
    }

    [Fact]
    public async Task Spero_discovery_lists_http_models_without_realtime()
    {
        await using var host = await StartSpero(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"spero-v1"}]}"""),
            "/v1/stt/health" => FixtureHost.Json("""{"models":["odesa-1-pro","odesa-1-fast","odesa-1-mini"]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Spero);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().Where(row => ((string?)row?["id"])?.StartsWith("spero/") == true).ToArray();
        Assert.Equal(4, models.Length);
        Assert.Contains(models, row => (string?)row?["id"] == "spero/spero-v1" && (string?)row?["type"] == "speech");
        Assert.All(models, row => Assert.DoesNotContain("realtime", row!.ToJsonString()));
        Assert.All(host.Requests.Where(r => r.Host == "api.spero.audio"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task Spero_native_speech_keeps_pcm_stream_and_billing_headers()
    {
        await using var host = await StartSpero(request =>
        {
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("Bearer " + Spero.Item2, request.Headers["Authorization"]);
            Assert.Equal("spero-v1", (string?)request.Body?["model"]);
            Assert.Equal("spero-m1", (string?)request.Body?["voice"]);
            Assert.True((bool?)request.Body?["stream"]);
            Assert.Equal("pcm", (string?)request.Body?["response_format"]);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            result.Headers.Add("X-Disclosure", "AI-generated audio");
            result.Headers.Add("X-Characters", "2");
            return WithUsage(result);
        });
        using var response = await host.PostAsync("/v1/audio/speech",
            """{"model":"spero/spero-v1","input":"Hi","voice":"spero-m1","stream":true,"response_format":"pcm"}""", Spero);
        response.EnsureSuccessStatusCode();
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("AI-generated audio", Assert.Single(response.Headers.GetValues("X-Disclosure")));
        Assert.Equal("0.00005", Assert.Single(response.Headers.GetValues("X-Cost-USD")));
    }

    [Fact]
    public async Task Spero_file_transcription_preserves_native_sse_and_compatibility_usage()
    {
        await using var host = await StartSpero(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Equal("Bearer " + Spero.Item2, request.Headers["Authorization"]);
            return WithUsage(FixtureHost.Sse("""{"type":"transcript.text.delta","chunk_id":0,"start":0,"end":1.25,"delta":"Hi"}""",
                """{"type":"transcript.text.done","text":"Hi","duration":1.25,"elapsed_s":0.20}""", "[DONE]"));
        });
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        form.Add(new StringContent("spero/odesa-1-mini"), "model");
        form.Add(new StringContent("true"), "stream");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Spero);
        Assert.Equal("text/event-stream", native.Content.Headers.ContentType?.MediaType);
        Assert.Contains("[DONE]", await GatewayTests.Success(native));
        using var compat = await host.PostAsync("/api/transcriptions/stream",
            """{"model":"spero/odesa-1-mini","audio":"AQID","inputAudioFormat":{"type":"wav"},"providerOptions":{"spero":{"language":"auto","smart_format":true,"transcription_mode":"clean"}}}""", Spero);
        var wire = await GatewayTests.Success(compat);
        Assert.Contains("chunk_id", wire);
        Assert.Contains("0.00005", wire);
        Assert.Contains("1.25", wire);
    }

    private static Task<FixtureHost> StartMobilerun(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, IDataProtectionProvider? protection = null)
        => FixtureHost.StartAsync(handler, configure: services =>
        {
            services.AddMobilerun().AddStreaikReferences();
            if (protection is not null) services.AddSingleton(protection);
        }, additionalHttpClients: ["mobilerun"]);
    private static Task<FixtureHost> StartSpero(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddSpero(), additionalHttpClients: ["spero"]);
    private static async Task<JsonNode> Initial(FixtureHost host)
    {
        using var response = await host.PostAsync("/v1/responses", $$"""{"model":"{{Model}}","input":"Start"}""", Mobilerun);
        return JsonNode.Parse(await GatewayTests.Success(response))!;
    }

    private static JsonNode Receipt(JsonNode result) => result["output"]!.AsArray().Last(row => (string?)row?["name"] == "mobilerun_session")!;
    private static HttpResponseMessage Create() => FixtureHost.Json($$$"""{"session":{"id":"{{{Session}}}","agentId":"{{{Agent}}}"}}""");
    private static HttpResponseMessage Send(FixtureHost.UpstreamRequest request, params string[] events)
    {
        Assert.Equal(Session, (string?)request.Body?["sessionId"]);
        Assert.Equal("Start", (string?)request.Body?["message"]);
        Assert.Equal("text/event-stream", request.Headers["Accept"]);
        var response = FixtureHost.Sse(events);
        response.Headers.Add("X-Chat-Session-Id", Session);
        return response;
    }

    private static HttpResponseMessage History(bool active, string part, string outcome = "completed") => FixtureHost.Json($$$$"""
        {"data":[{"id":"a","role":"assistant","parts":[{{{{part}}}}]}],"turn":{"turnActive":{{{{(active ? "true" : "false")}}}},"turnState":{"id":"{{{{Turn}}}}","outcome":{{{{(active ? "null" : "\"" + outcome + "\"")}}}}}}}
        """);

    private static HttpResponseMessage WithUsage(HttpResponseMessage response)
    {
        response.Headers.Add("X-Cost-USD", "0.00005");
        response.Headers.Add("X-Audio-Seconds", "1.25");
        response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        return response;
    }
}
