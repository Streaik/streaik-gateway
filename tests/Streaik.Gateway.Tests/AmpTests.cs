using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class AmpTests
{
    private const string Model = "amp/anthropic/claude-fixture", Base = "/api/v2/threads", Thread = Base + "/T-fixture";
    private const string User = "M-AAAAAAAAAAAAAAAAAAAAAA", Tool = "TU-BBBBBBBBBBBBBBBBBBBBBB";
    private static readonly (string, string) Pat = ("X-Amp-Key", "amp-fixture-pat");

    [Fact]
    public async Task Discovery_uses_the_PAT_and_keeps_model_and_agent_mode_ids()
    {
        await using var host = await Start(request => request.Path == Base + "/models?project=team%2Frepo"
            ? FixtureHost.Json("""{"models":[{"id":"anthropic/claude-fixture","displayName":"Claude","reasoningEfforts":["high"],"speeds":["standard"]},{"id":"external-agent:fixture","displayName":"External","reasoningEfforts":[],"speeds":[]},{"id":"external-agent:fixture","displayName":"Duplicate","reasoningEfforts":[],"speeds":[]}]}""")
            : throw new InvalidOperationException(request.Path));
        using var response = await host.GetAsync("/v1/models", Pat);
        var catalog = (await Body(response))["data"]!.AsArray();
        var amp = catalog.Where(row => ((string?)row?["id"])?.StartsWith("amp/", StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(2, amp.Length);
        Assert.Contains(amp, row => (string?)row?["id"] == Model);
        Assert.Contains(amp, row => (string?)row?["id"] == "amp/external-agent:fixture");
        Assert.All(amp, row => Assert.Equal("agent", (string?)row?["tags"]?[0]));
        var upstream = Assert.Single(host.Requests, request => request.Host == "ampcode.com");
        Assert.Equal("Bearer " + Pat.Item2, upstream.Headers["Authorization"]);
    }

    [Fact]
    public async Task Reconnect_reconciles_message_replacements_and_new_turns_send_only_the_frontier()
    {
        string? followupId = null;
        await using var host = await Start(request => request.Path switch
        {
            Base => Created(),
            Thread + "/events?cursor=0" => FixtureHost.Sse(Message(1, User, "user"), State("working"), Ready(1),
                Message(2, "assistant-1", "assistant", "old snapshot", input: 100)),
            Thread + "/events?cursor=2" => FixtureHost.Sse(Message(2, "assistant-1", "assistant", "old snapshot", input: 100),
                Message(3, "assistant-1", "assistant", "first answer", "end_turn", 7), State("idle"), Ready(3)),
            Thread + "/events?cursor=3" when followupId is null => FixtureHost.Sse(State("idle"), Ready(3)),
            Thread + "/messages" => Accept(request),
            Thread + "/events?cursor=3" => FixtureHost.Sse(Message(4, followupId!, "user"),
                Message(5, "assistant-2", "assistant", "second answer", "end_turn", 3), State("idle"), Ready(5)),
            Thread + "/events?cursor=5" => FixtureHost.Sse(State("idle"), Ready(5)),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", $$$"""{"model":"{{{Model}}}","input":"first","amp":{"title":"Review","reasoningEffort":"high","orbSandbox":"isolated"}}""", Pat);
        var initial = await Body(first);
        Assert.Equal("completed", (string?)initial["status"]);
        Assert.Contains("first answer", initial.ToJsonString());
        Assert.DoesNotContain("old snapshot", initial.ToJsonString());
        Assert.Equal(12, (int?)initial["usage"]?["input_tokens"]);
        Assert.Equal(2, (int?)initial["usage"]?["output_tokens"]);
        var create = Assert.Single(host.Requests, r => r.Path == Base);
        Assert.Equal("team/repo", (string?)create.Body?["project"]);
        Assert.Equal("anthropic/claude-fixture", (string?)create.Body?["model"]);
        Assert.Equal("high", (string?)create.Body?["reasoningEffort"]);
        Assert.Equal("isolated", (string?)create.Body?["orbSandbox"]);
        var replay = new JsonArray(Receipt(initial).DeepClone(), JsonNode.Parse("""{"role":"user","content":"second"}"""));
        var priorCount = host.Requests.Count;
        using var differentPat = await Responses(host, (JsonArray)replay.DeepClone(), (Pat.Item1, "different-pat"));
        Assert.Equal(HttpStatusCode.Forbidden, differentPat.StatusCode);
        Assert.Equal(priorCount, host.Requests.Count);
        using var second = await Responses(host, (JsonArray)replay.DeepClone(), Pat);
        Assert.Contains("second answer", await GatewayTests.Success(second));
        using var retry = await Responses(host, replay, Pat);
        Assert.Contains("second answer", await GatewayTests.Success(retry));
        Assert.Single(host.Requests, r => r.Path == Base);
        Assert.Single(host.Requests, r => r.Path == Thread + "/messages");
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/usage", StringComparison.Ordinal));

        HttpResponseMessage Accept(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("second", (string?)request.Body?["message"]);
            Assert.Equal(2, request.Body!.AsObject().Count);
            followupId = (string)request.Body["messageID"]!;
            Assert.Matches("^M-[0-9A-Za-z]{22}$", followupId);
            return FixtureHost.Json(JsonSerializer.Serialize(new { thread = new { id = "T-fixture" }, messageID = followupId }), HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task Compatibility_chat_replays_native_approval_and_the_same_thread()
    {
        var denied = false;
        const string pending = $$"""{"type":"approvals","approvals":[{"toolCallID":"{{Tool}}","toolName":"read_file","args":{"path":"README.md"},"context":"thread","createdAt":"2026-01-01T00:00:00Z"}]}""";
        await using var host = await Start(request => request.Path switch
        {
            Base => Created(),
            Thread + "/events?cursor=0" => FixtureHost.Sse(Message(1, User, "user"), Message(2, "assistant-pre", "assistant", "before approval", "tool_use", 7),
                State("awaiting_approval"), pending, Ready(2)),
            Thread + "/approvals/" + Tool => Deny(request),
            Thread + "/events?cursor=2" when denied => FixtureHost.Sse(Message(3, "assistant-final", "assistant", "denied safely", "end_turn", 3),
                State("idle"), """{"type":"approvals","approvals":[]}""", Ready(3)),
            _ => throw new InvalidOperationException(request.Path)
        });
        var chat = JsonNode.Parse($$$"""{"id":"amp-chat","model":"{{{Model}}}","providerMetadata":{"amp":{"speed":"fast"}},"messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"check"}]}]}""")!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Pat);
        var initial = await GatewayTests.Success(first);
        Assert.DoesNotContain("before approval", initial);
        var chunks = Frames(initial).ToArray();
        Assert.Equal("fast", (string?)host.Requests.Single(r => r.Path == Base).Body?["speed"]);
        var approval = chunks.Single(item => (string?)item["type"] == "tool-approval-request");
        var proposal = chunks.Single(item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], approval["toolCallId"]));
        var receipt = chunks.Last(item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("amp-session-", StringComparison.Ordinal) == true);
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "amp_session", ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = proposal["toolName"]!.DeepClone(), ["state"] = "approval-responded",
                ["providerExecuted"] = true, ["toolCallId"] = proposal["toolCallId"]!.DeepClone(), ["input"] = proposal["input"]!.DeepClone(),
                ["toolMetadata"] = proposal["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = false } }) });
        using var resumed = await host.PostAsync("/api/chat", chat.ToJsonString(), Pat);
        var completed = await GatewayTests.Success(resumed);
        Assert.Contains("before approval", completed);
        Assert.Contains("denied safely", completed);
        Assert.Single(host.Requests, r => r.Path == Thread + "/approvals/" + Tool);
        Assert.DoesNotContain(host.Requests, r => r.Path is Thread + "/messages" or Thread + "/interrupt");

        HttpResponseMessage Deny(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("deny", (string?)request.Body?["decision"]);
            denied = true;
            return FixtureHost.Json($$"""{"threadID":"T-fixture","toolCallID":"{{Tool}}","decision":"deny"}""");
        }
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    public async Task Native_compatibility_routes_replay_the_thread_receipt(string route)
    {
        string? followupId = null;
        await using var host = await Start(request => request.Path switch
        {
            Base => Created(),
            Thread + "/events?cursor=0" => FixtureHost.Sse(Message(1, User, "user"), Message(2, "assistant-first", "assistant", "initial answer", "end_turn", 2), State("idle"), Ready(2)),
            Thread + "/events?cursor=2" when followupId is null => FixtureHost.Sse(State("idle"), Ready(2)),
            Thread + "/messages" => Accept(request),
            Thread + "/events?cursor=2" => FixtureHost.Sse(Message(3, followupId!, "user"), Message(4, "assistant-next", "assistant", "next answer", "end_turn", 2), State("idle"), Ready(4)),
            _ => throw new InvalidOperationException(request.Path)
        });
        var chatCompletions = route == "/v1/chat/completions";
        var input = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "first" });
        var request = new JsonObject { ["model"] = Model, ["messages"] = input, ["max_tokens"] = 100,
            ["amp"] = new JsonObject { ["speed"] = "fast" } };
        using var first = await host.PostAsync(route, request.ToJsonString(), Pat);
        var result = await Body(first);
        Assert.Contains("initial answer", result.ToJsonString());
        Assert.Equal("fast", (string?)host.Requests.Single(r => r.Path == Base).Body?["speed"]);
        input.Add(chatCompletions
            ? new JsonObject { ["role"] = "assistant", ["content"] = "initial answer", ["amp"] = result["choices"]![0]!["message"]!["amp"]!.DeepClone() }
            : new JsonObject { ["role"] = "assistant", ["content"] = result["content"]!.DeepClone() });
        input.Add(new JsonObject { ["role"] = "user", ["content"] = "next" });
        using var second = await host.PostAsync(route, request.ToJsonString(), Pat);
        Assert.Contains("next answer", await GatewayTests.Success(second));
        Assert.Single(host.Requests, r => r.Path == Base);

        HttpResponseMessage Accept(FixtureHost.UpstreamRequest upstream)
        {
            Assert.Equal("next", (string?)upstream.Body?["message"]);
            followupId = (string)upstream.Body!["messageID"]!;
            return FixtureHost.Json(JsonSerializer.Serialize(new { thread = new { id = "T-fixture" }, messageID = followupId }), HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task Attachment_rejection_does_not_create_an_upstream_thread()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var result = await host.PostAsync("/v1/responses", $$"""{"model":"{{Model}}","input":[{"role":"user","content":[{"type":"input_text","text":"read"},{"type":"input_image","image_url":"https://example.test/a.png"}]}]}""", Pat);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Aborting_a_live_stream_interrupts_the_owned_thread()
    {
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request => request.Path switch
        {
            Base => Created(),
            Thread + "/events?cursor=0" => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new OpenStream(listening)) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } },
            Thread + "/interrupt" => Stop(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent($$"""{"model":"{{Model}}","input":"check","stream":true}""", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation(Pat.Item1, Pat.Item2);
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await listening.Task.WaitAsync(TimeSpan.FromSeconds(10));
        response.Dispose();
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        HttpResponseMessage Stop(FixtureHost.UpstreamRequest upstream)
        {
            Assert.Equal("POST", upstream.Method);
            interrupted.TrySetResult();
            return new(HttpStatusCode.NoContent);
        }
    }

    private sealed class OpenStream(TaskCompletionSource listening) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            listening.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddAmp().AddStreaikReferences(),
            configureHost: builder => builder.Configuration["Providers:amp:Project"] = "team/repo", additionalHttpClients: ["amp"]);
    private static HttpResponseMessage Created() => FixtureHost.Json("""{"thread":{"id":"T-fixture","url":"https://ampcode.com/threads/T-fixture","model":"anthropic/claude-fixture"}}""", HttpStatusCode.Created);
    private static Task<HttpResponseMessage> Responses(FixtureHost host, JsonArray items, (string, string) key)
        => host.PostAsync("/v1/responses", new JsonObject { ["model"] = Model, ["input"] = items }.ToJsonString(), key);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static JsonNode Receipt(JsonNode result) => result["output"]!.AsArray().Last(item => (string?)item?["name"] == "amp_session")!;
    private static string State(string state) => JsonSerializer.Serialize(new { type = "agent_state", state });
    private static string Ready(int cursor) => JsonSerializer.Serialize(new { type = "ready", cursor });
    private static string Message(int cursor, string id, string role, string? text = null, string? reason = null, int? input = null)
        => JsonSerializer.Serialize(new { type = "message", cursor, message = new { messageID = id, role, content = new[] { new { type = "text", text } }, stopReason = reason,
            usage = input is { } value ? new { model = "claude-fixture", inputTokens = value, outputTokens = 2, cacheCreationInputTokens = 2, cacheReadInputTokens = 3 } : null } });
    private static IEnumerable<JsonNode> Frames(string stream) => stream.Split('\n').Select(line => line.TrimEnd('\r'))
        .Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!);
}
