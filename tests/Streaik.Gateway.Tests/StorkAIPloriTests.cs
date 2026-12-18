using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class StorkAIPloriTests
{
    private const string Workspace = "6ed71319-0451-4f4d-8a8b-fadf697b1cf7";
    private const string Agent = "79a8312d-4284-4a80-bad0-e92c6648cfc1";
    private const string Session = "eed2b759-7320-41f0-a4e8-a311f30bebfe";
    private const string ReceiptId = "a3179b81-37cb-41b8-8eef-c2a165b8bb35";
    private const string WorkspaceModel = "plori/workspace/" + Workspace;
    private const string AgentModel = "plori/agent/" + Agent;
    private const string WorkspaceRuns = "/v1/workspaces/" + Workspace + "/runs";
    private static readonly (string, string) Stork = ("X-StorkAI-Key", "sk_stork_fixture");
    private static readonly (string, string) Plori = ("X-Plori-Key", "plori_sk_fixture");

    [Theory]
    [InlineData("talking-photo", 10)]
    [InlineData("singing-video", 60)]
    public async Task StorkVideoAcceptsAudioWithoutAPromptAndDownloadsTheCorrectJob(string model, int pollSeconds)
    {
        var path = "/api/v1/" + model;
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            var p when p == path => FixtureHost.Json("""{"id":"video-fixture","status":"queued","credits_held":25}""", HttpStatusCode.Accepted),
            var p when p == path + "?id=video-fixture" => ++polls == 1
                ? FixtureHost.Json("""{"id":"video-fixture","status":"running","progress":0.4}""")
                : FixtureHost.Json("""{"id":"video-fixture","status":"succeeded","video_url":"https://assets.example.test/video.mp4?signature=private","credits_charged":25}"""),
            "/video.mp4?signature=private" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var created = await host.PostAsync("/api/videos", $$"""
            {"model":"storkai/{{model}}","image":{"type":"url","url":"https://example.test/portrait.jpg"},
             "inputReferences":[{"type":"url","url":"https://example.test/speech.mp3","mediaType":"audio/mpeg"}]}
            """, Stork, ("Idempotency-Key", "video-fixture-request"));
        var start = await Read(created);
        var operation = (string)start["operation"]!;
        Assert.StartsWith("storkai/", operation);
        Assert.DoesNotContain("video-fixture", operation);
        Assert.Equal(TimeSpan.FromSeconds(pollSeconds), created.Headers.RetryAfter?.Delta);
        using var pending = await host.GetAsync("/api/videos/" + operation, Stork);
        Assert.Equal("pending", (string?)(await Read(pending))["status"]);
        Assert.Equal(TimeSpan.FromSeconds(pollSeconds), pending.Headers.RetryAfter?.Delta);
        using var completed = await host.GetAsync("/api/videos/" + operation, Stork);
        var video = await Read(completed);
        Assert.Equal("completed", (string?)video["status"]);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.Equal("video/mp4", (string?)video["videos"]![0]!["mediaType"]);
        Assert.DoesNotContain("signature=private", video.ToJsonString());
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("Bearer " + Stork.Item2, submit.Headers["Authorization"]);
        Assert.Equal("video-fixture-request", submit.Headers["Idempotency-Key"]);
        Assert.Equal("https://example.test/portrait.jpg", (string?)submit.Body!["image_url"]);
        Assert.Equal("https://example.test/speech.mp3", (string?)submit.Body["audio_url"]);
        Assert.Null(submit.Body["text"]);
        var asset = Assert.Single(host.Requests, r => r.Host == "assets.example.test");
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.False(asset.Headers.ContainsKey("Idempotency-Key"));
    }

    [Theory]
    [InlineData("talking-photo", "{}", "image_url")]
    [InlineData("talking-photo", "{\"image_url\":\"https://example.test/photo.png\",\"text\":\"Hello\"}", "voice_id")]
    [InlineData("talking-photo", "{\"image_url\":\"https://example.test/photo.png\",\"text\":\"Hello\",\"audio_url\":\"https://example.test/song.mp3\"}", "not both")]
    [InlineData("singing-video", "{\"image_url\":\"https://example.test/photo.png\"}", "audio_url")]
    [InlineData("singing-video", "{\"image_url\":\"https://example.test/photo.png\",\"audio_url\":\"https://example.test/song.mp3\",\"seconds\":14}", "15 and 330")]
    public async Task StorkRejectsInvalidVideoBeforeCreatingABillableJob(string model, string options, string problem)
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        var body = new JsonObject { ["model"] = "storkai/" + model,
            ["providerOptions"] = new JsonObject { ["storkai"] = JsonNode.Parse(options) } };
        using var invalid = await host.PostAsync("/api/videos", body.ToJsonString(), Stork);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Contains(problem, await invalid.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task TalkingPhotoChatUsesTheExistingVideoToolAndSingingVideoStaysDedicated()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/talking-photo" => FixtureHost.Json("""{"id":"chat-video","status":"queued"}""", HttpStatusCode.Accepted),
            "/api/v1/talking-photo?id=chat-video" => FixtureHost.Json("""{"id":"chat-video","status":"succeeded","video_url":"https://assets.example.test/chat.mp4"}"""),
            "/chat.mp4" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string input = """
            {"model":"storkai/talking-photo","providerMetadata":{"storkai":{"audio_url":"https://example.test/clip.mp3"}},
             "messages":[{"id":"m1","role":"user","parts":[{"type":"file","mediaType":"image/jpeg","url":"https://example.test/photo.jpg"}]}]}
            """;
        using var response = await host.PostAsync("/api/chat", input, Stork);
        var events = GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray();
        Assert.Contains(events, e => (string?)e["type"] == "tool-output-available" && e["preliminary"]?.GetValue<bool>() != true);
        using var unsupported = await host.PostAsync("/api/chat", input.Replace("talking-photo", "singing-video", StringComparison.Ordinal), Stork);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Contains("dedicated video endpoint", await unsupported.Content.ReadAsStringAsync());
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task StorkSpeechPollsToMp3AndReturnsNativeAccounting()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/speech" => FixtureHost.Json("""{"id":"voice-fixture","status":"queued"}""", HttpStatusCode.Accepted),
            "/api/v1/speech?id=voice-fixture" => FixtureHost.Json("""{"id":"voice-fixture","status":"done","seconds":3,"credits":5,"audio_url":"https://assets.example.test/audio.mp3"}"""),
            "/audio.mp3" => Asset("audio/mpeg"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var invalid = await host.PostAsync("/api/speech", """{"model":"storkai/speech","text":"Hello","outputFormat":"wav","voice":"en-ava"}""", Stork);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync("/api/speech", """{"model":"storkai/speech","text":"Hello","voice":"en-ava"}""", Stork);
        var speech = await Read(response);
        Assert.Equal(5, (int?)speech["providerMetadata"]!["storkai"]!["credits"]);
        Assert.Equal("Hello", (string?)host.Requests.First(r => r.Method == "POST").Body!["text"]);
        Assert.Equal("en-ava", (string?)host.Requests.First(r => r.Method == "POST").Body!["voice_id"]);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "assets.example.test").Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PloriListsRunnableWorkspaceAndAgentModelsEvenWhenWorkspaceAccessIsGated(bool gated)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/workspaces" => gated ? FixtureHost.Json("""{"error":"not found"}""", HttpStatusCode.NotFound)
                : Json(new { workspaces = new[] { new { id = Workspace, name = "Workbench", state = "active" },
                    new { id = Session, name = "Unavailable", state = "deleting" } } }),
            "/v1/agents" => Json(new[] { new { id = Agent, name = "Reader", deleting = false }, new { id = Session, name = "Deleting", deleting = true } }),
            _ => FixtureHost.Reply(r)
        });
        using var response = await host.GetAsync("/v1/models", Plori, Stork);
        var models = (await Read(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == AgentModel && (string?)m?["type"] == "language");
        Assert.Equal(!gated, models.Any(m => (string?)m?["id"] == WorkspaceModel));
        Assert.DoesNotContain(models, m => ((string?)m?["id"])?.Contains(Session, StringComparison.Ordinal) == true);
        Assert.Contains(models, m => (string?)m?["id"] == "storkai/singing-video" && (string?)m?["type"] == "video");
        Assert.All(host.Requests.Where(r => r.Host == "api.plori.ai"), r => Assert.Equal("Bearer " + Plori.Item2, r.Headers["Authorization"]));
    }

    [Fact]
    public async Task PloriVercelReceiptWorksAcrossHostsAndRejectsTamperingAndWrongKeys()
    {
        var keys = new EphemeralDataProtectionProvider();
        JsonObject tool;
        await using (var first = await Start(r => StandardRun(r, "run-one"), keys))
        {
            using var response = await first.PostAsync("/api/chat", VercelTurn(WorkspaceModel, "First question").ToJsonString(), Plori,
                ("Idempotency-Key", "first-workspace-turn"));
            var events = GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray();
            var input = Assert.Single(events, e => (string?)e["type"] == "tool-input-available" && (string?)e["toolName"] == "plori_session");
            var output = Assert.Single(events, e => (string?)e["type"] == "tool-output-available" && JsonNode.DeepEquals(input["toolCallId"], e["toolCallId"]));
            Assert.True((bool?)output["providerExecuted"]);
            tool = new() { ["type"] = "dynamic-tool", ["toolName"] = "plori_session", ["providerExecuted"] = true,
                ["state"] = "output-available", ["toolCallId"] = input["toolCallId"]!.DeepClone(), ["output"] = output["output"]!.DeepClone() };
            var started = Assert.Single(first.Requests, r => r.Method == "POST");
            Assert.Null(started.Body!["session_id"]);
            Assert.Null(started.Body["executor_agent_id"]);
            Assert.Equal("first-workspace-turn", started.Headers["Idempotency-Key"]);
        }

        await using var second = await Start(r => StandardRun(r, "run-two"), keys);
        using var wrong = await second.PostAsync("/api/chat", VercelTurn(WorkspaceModel, "Follow up", tool).ToJsonString(), (Plori.Item1, "plori_sk_other"));
        await AssertDenied(wrong);
        using var crossTarget = await second.PostAsync("/api/chat", VercelTurn(AgentModel, "Follow up", tool).ToJsonString(), Plori);
        await AssertDenied(crossTarget);
        var forged = (JsonObject)tool.DeepClone();
        forged["toolCallId"] = "plori-session-other-item";
        using var tampered = await second.PostAsync("/api/chat", VercelTurn(WorkspaceModel, "Follow up", forged).ToJsonString(), Plori);
        await AssertDenied(tampered);
        Assert.Empty(second.Requests);
        using var resumed = await second.PostAsync("/api/chat", VercelTurn(WorkspaceModel, "Follow up", tool).ToJsonString(), Plori);
        Assert.Contains("Reply run-two", await GatewayTests.Success(resumed));
        var submit = Assert.Single(second.Requests, r => r.Method == "POST");
        Assert.Equal(Session, (string?)submit.Body!["session_id"]);
        Assert.Equal("Follow up", (string?)submit.Body["message"]);
    }

    [Fact]
    public async Task PloriFollowsQueuedMessageToItsOwnRunAndNeverReturnsTheOlderRun()
    {
        await using var host = await Start(r => r.Path switch
        {
            WorkspaceRuns => Json(new { session_id = Session, status = "queued", run_id = "older-run", steer_id = ReceiptId }, HttpStatusCode.Accepted),
            "/v1/workspaces/" + Workspace + "/messages/" + ReceiptId => Json(new { state = "started", run_id = "new-run" }),
            "/v1/runs/new-run" => Json(new { id = "new-run", status = "finished", final_text = "New reply", credits = 20000, uncached_input_tokens = 13, output_tokens = 2, tokens = 15 }),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/responses", new JsonObject { ["model"] = WorkspaceModel, ["input"] = "Follow receipt" }.ToJsonString(), Plori);
        var result = await Read(response);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Contains("New reply", result.ToJsonString());
        Assert.Equal(0.02m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
        Assert.DoesNotContain(host.Requests, r => r.Path == "/v1/runs/older-run");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PloriChatCompletionsReturnsAReplayableReceipt(bool stream)
    {
        var runNumber = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "POST") ++runNumber;
            return StandardRun(r, "chat-run-" + runNumber);
        });
        var first = new JsonObject { ["model"] = WorkspaceModel, ["stream"] = stream,
            ["messages"] = JsonNode.Parse("""[{"role":"user","content":"Read the report"}]""") };
        using var response = await host.PostAsync("/v1/chat/completions", first.ToJsonString(), Plori);
        JsonNode? receipt;
        if (stream)
        {
            var events = GatewayTests.StreamParts(await GatewayTests.Success(response));
            receipt = Assert.Single(events.SelectMany(e => e["choices"]?.AsArray() ?? new JsonArray())
                .Select(c => c?["delta"]?["plori"]).OfType<JsonNode>());
        }
        else receipt = (await Read(response))["choices"]![0]!["message"]!["plori"];
        Assert.NotNull(receipt);
        var messages = first["messages"]!.AsArray();
        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "First result", ["plori"] = receipt.DeepClone() });
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = "Summarize it" });
        first["stream"] = false;
        using var resumed = await host.PostAsync("/v1/chat/completions", first.ToJsonString(), Plori);
        Assert.Contains("Reply chat-run-2", await GatewayTests.Success(resumed));
        Assert.Equal(Session, (string?)host.Requests.Last(r => r.Method == "POST").Body!["session_id"]);
    }

    [Fact]
    public async Task PloriRejectsRawSessionOverridesBeforeAnyProviderCall()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        var request = new JsonObject { ["model"] = WorkspaceModel, ["input"] = "Read the report",
            ["plori"] = new JsonObject { ["session_id"] = Session } };
        using var rejected = await host.PostAsync("/v1/responses", request.ToJsonString(), Plori);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Contains("protected tool receipt", await rejected.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task PloriAgentPausesWithAnOwnerLinkAndDoesNotSubmitAnApproval()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents/" + Agent + "/runs" => Json(new { run_id = "paused-run", session_id = Session }, HttpStatusCode.Accepted),
            "/v1/runs/paused-run" => Json(new { id = "paused-run", status = "awaiting_input", agent_id = Agent }),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/messages", new JsonObject { ["model"] = AgentModel, ["max_tokens"] = 64,
            ["messages"] = JsonNode.Parse("""[{"role":"user","content":"Read the report"}]""") }.ToJsonString(), Plori);
        var result = await Read(response);
        Assert.Equal("pause_turn", (string?)result["stop_reason"]);
        Assert.Contains("plori_session", result.ToJsonString());
        Assert.Contains("Open in Plori", result.ToJsonString());
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    private static HttpResponseMessage StandardRun(FixtureHost.UpstreamRequest request, string run) => request.Path switch
    {
        WorkspaceRuns => Json(new { run_id = run, session_id = Session, workspace_id = Workspace, executor_agent_id = Agent }, HttpStatusCode.Accepted),
        var p when p == "/v1/runs/" + run => Json(new { id = run, thread_id = Session, status = "completed", final_text = "Reply " + run }),
        _ => throw new InvalidOperationException(request.Path)
    };

    private static JsonObject VercelTurn(string model, string message, JsonObject? tool = null)
    {
        var messages = new JsonArray();
        if (tool is not null) messages.Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(tool.DeepClone()) });
        messages.Add(new JsonObject { ["id"] = "user", ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }) });
        return new() { ["model"] = model, ["messages"] = messages };
    }

    private static async Task AssertDenied(HttpResponseMessage response)
        => Assert.True(response.StatusCode == HttpStatusCode.Forbidden || (await response.Content.ReadAsStringAsync()).Contains("Plori session receipt", StringComparison.Ordinal));

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, IDataProtectionProvider? protection = null)
        => FixtureHost.StartAsync(reply, configure: services =>
        {
            services.AddStorkAI().AddPlori().AddStreaikReferences();
            if (protection is not null) services.AddSingleton(protection);
        }, additionalHttpClients: ["storkai", "storkai-assets", "plori"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => FixtureHost.Json(JsonSerializer.Serialize(value), status);
    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
