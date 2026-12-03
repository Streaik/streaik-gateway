using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;
using Streaik.Gateway.AzureAuth;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class CopilotTests
{
    private const string Model = "copilot/copilot", Base = "/beta/copilot/conversations", GraphId = "fixture/123";
    private const string Completions = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", ApiChat = "/api/chat";
    private const string User = "11111111-1111-1111-1111-111111111111", Tenant = "33333333-3333-3333-3333-333333333333";
    private const string OtherUser = "22222222-2222-2222-2222-222222222222", OtherTenant = "44444444-4444-4444-4444-444444444444";
    private const string SourceUrl = "https://contoso.sharepoint.com/sites/engineering/plan.docx";

    [Theory]
    [InlineData(Completions, false)]
    [InlineData(Completions, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(ApiChat, true)]
    public async Task Maps_Graph_turns_and_grounding_to_native_contracts(string route, bool stream)
    {
        var graph = new Graph();
        await using var host = await StartAsync(graph);
        var request = Request(route, stream);
        SetOptions(request, route, new JsonObject { ["timeZone"] = "Europe/Amsterdam" });
        using var reply = await host.PostAsync(route, request.ToJsonString(), Caller());
        var body = await reply.Content.ReadAsStringAsync();
        Assert.True(reply.IsSuccessStatusCode, body);
        Assert.Equal(stream ? "text/event-stream" : "application/json", reply.Content.Headers.ContentType?.MediaType);
        var events = Parse(body, stream);
        Assert.Equal("Grounded answer", Text(events, route, stream));
        var metadata = ResultMetadata(events, route, stream);
        var source = Assert.Single(metadata["sources"]!.AsArray())!;
        Assert.Equal(SourceUrl, (string?)source["url"]);
        Assert.Equal("Project plan", (string?)source["title"]);
        Assert.NotEmpty((string)metadata["continuation"]!);
        Assert.DoesNotContain("fixture/123", body);
        Assert.DoesNotContain("private-attribution-data", body);
        Assert.DoesNotContain("graph-token", body);
        var creation = Creation(events, route, stream);
        Assert.NotEmpty((string)creation["output"]!["continuation"]!);
        if (route == ApiChat)
        {
            var call = Assert.Single(events, e => (string?)e["type"] == "tool-input-available");
            Assert.Equal("create_conversation", (string?)call["toolName"]);
            Assert.True((bool)call["providerExecuted"]!);
            Assert.True((bool)creation["providerExecuted"]!);
            Assert.Equal((string?)call["toolCallId"], (string?)creation["toolCallId"]);
            Assert.True(Array.IndexOf(events, creation) < Array.FindIndex(events, e => (string?)e["type"] == "text-delta"));
        }
        else
        {
            Assert.Equal("create_conversation", (string?)creation["name"]);
            Assert.True((bool)creation["provider_executed"]!);
        }
        if (route == ApiChat) Assert.Equal(SourceUrl, (string?)Assert.Single(events, e => (string?)e["type"] == "source-url")["url"]);
        Assert.Collection(graph.Calls, create => Assert.Equal(Base, create.Path), chat =>
        {
            Assert.Equal($"{Base}/fixture%2F123/{(stream ? "chatOverStream" : "chat")}", chat.Path);
            Assert.Equal("Find the plan", (string?)chat.Body["message"]?["text"]);
            Assert.Equal("Europe/Amsterdam", (string?)chat.Body["locationHint"]?["timeZone"]);
        });
        Assert.All(graph.Calls, call => Assert.Equal($"Bearer graph-token-{Tenant}-{User}", call.Auth));
    }

    [Theory]
    [InlineData(ApiChat, false)]
    [InlineData(Responses, false)]
    [InlineData(ApiChat, true)]
    [InlineData(Responses, true)]
    public async Task Commits_the_last_Graph_event_at_EOF_without_a_blank_line_or_done_marker(string route, bool differentEcho)
    {
        var graph = new Graph { FinalEventAtEof = true, DifferentEcho = differentEcho };
        await using var host = await StartAsync(graph);
        using var reply = await host.PostAsync(route, Request(route, true).ToJsonString(), Caller());
        var wire = await reply.Content.ReadAsStringAsync();
        var events = Parse(wire, true);
        Assert.DoesNotContain(events, e => (string?)e["type"] == "error");
        Assert.Equal("Grounded answer", Text(events, route, true));
        Assert.NotEmpty((string)ResultMetadata(events, route, true)["continuation"]!);
    }

    [Theory]
    [InlineData(ApiChat)]
    [InlineData(Responses)]
    public async Task Creation_receipt_survives_an_incomplete_answer_and_can_resume_only_as_its_owner(string route)
    {
        var graph = new Graph { Truncated = true };
        await using var host = await StartAsync(graph);
        using var incomplete = await host.PostAsync(route, Request(route, true).ToJsonString(), Caller());
        var events = Parse(await incomplete.Content.ReadAsStringAsync(), true);
        Assert.Contains(events, e => (string?)e["type"] == "error");
        Assert.DoesNotContain(events, e => (string?)e["type"] is "finish" or "response.completed");
        var activity = Creation(events, route, true);
        var reference = (string)activity["output"]!["continuation"]!;

        var follow = Request(route, true, "When is it due?");
        if (route == ApiChat)
        {
            var metadata = Assert.Single(events, e => (string?)e["type"] == "message-metadata")["messageMetadata"]!;
            follow["messages"]!.AsArray().Insert(0, new JsonObject { ["id"] = "prior", ["role"] = "assistant",
                ["metadata"] = metadata.DeepClone(), ["parts"] = new JsonArray(new JsonObject {
                    ["type"] = "dynamic-tool", ["toolName"] = "create_conversation", ["toolCallId"] = activity["toolCallId"]!.DeepClone(),
                    ["providerExecuted"] = true, ["state"] = "output-available", ["output"] = activity["output"]!.DeepClone() }) });
        }
        else SetOptions(follow, route, new JsonObject { ["continuation"] = reference });

        var body = follow.ToJsonString();
        using var otherUser = await host.PostAsync(route, body, Caller(OtherUser));
        Assert.Equal(HttpStatusCode.BadRequest, otherUser.StatusCode);
        using var tampered = await host.PostAsync(route, body.Replace(reference, "invalid-reference"), Caller());
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        Assert.Equal(2, graph.Calls.Count);
        Assert.Single(graph.Tokens);

        graph.Truncated = false;
        using var recovered = await host.PostAsync(route, body, Caller());
        var recoveredWire = await recovered.Content.ReadAsStringAsync();
        var recoveredEvents = Parse(recoveredWire, true);
        Assert.Equal("Follow-up answer", Text(recoveredEvents, route, true));
        Assert.DoesNotContain("create_conversation", recoveredWire);
        Assert.DoesNotContain("streaik_copilot_activity", recoveredWire);
        Assert.NotEmpty((string)ResultMetadata(recoveredEvents, route, true)["continuation"]!);
        Assert.Equal(1, graph.Calls.Count(call => call.Path == Base));
        Assert.DoesNotContain(reference, graph.Calls.Last().Body.ToJsonString());
    }

    [Theory]
    [InlineData("event: error\r\ndata: {\"message\":\"tenant-private\"}")]
    [InlineData("data: {\"messages\":[")]
    public async Task An_incomplete_or_explicitly_failed_tail_is_not_a_successful_turn(string tail)
    {
        var graph = new Graph { Tail = tail };
        await using var host = await StartAsync(graph);
        using var reply = await host.PostAsync(Responses, Request(Responses, true).ToJsonString(), Caller());
        var wire = await reply.Content.ReadAsStringAsync();
        var events = Parse(wire, true);
        Assert.Contains(events, e => (string?)e["type"] == "error");
        Assert.DoesNotContain(events, e => (string?)e["type"] == "response.completed");
        Assert.DoesNotContain("tenant-private", wire);
    }

    [Fact]
    public async Task Api_chat_replays_assistant_metadata_and_native_calls_share_the_protected_reference()
    {
        var graph = new Graph();
        await using var host = await StartAsync(graph);
        using var first = await host.PostAsync(ApiChat, Request(ApiChat, true).ToJsonString(), Caller());
        var events = Parse(await first.Content.ReadAsStringAsync(), true);
        var finish = events.Last();
        var metadata = ResultMetadata(events, ApiChat, true);

        var follow = Request(ApiChat, true, "When is it due?");
        follow["messages"]!.AsArray().Insert(0, new JsonObject { ["id"] = "a", ["role"] = "assistant",
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Grounded answer" }),
            ["metadata"] = finish["messageMetadata"]!.DeepClone() });
        using var second = await host.PostAsync(ApiChat, follow.ToJsonString(), Caller());
        var followEvents = Parse(await second.Content.ReadAsStringAsync(), true);
        Assert.True(second.IsSuccessStatusCode);
        Assert.Equal("Follow-up answer", Text(followEvents, ApiChat, true));
        Assert.Equal(1, graph.Calls.Count(call => call.Path == Base));

        var native = Request(Responses, false, "When is it due?");
        SetOptions(native, Responses, new JsonObject { ["continuation"] = metadata["continuation"]!.DeepClone() });
        using var nativeReply = await host.PostAsync(Responses, native.ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.OK, nativeReply.StatusCode);
        Assert.Equal(1, graph.Calls.Count(call => call.Path == Base));
    }

    [Fact]
    public async Task Continuations_are_bound_to_the_delegated_tenant_and_user_and_app_tokens_are_rejected()
    {
        var graph = new Graph();
        await using var host = await StartAsync(graph);
        using var initial = await host.PostAsync(Completions, Request(Completions, false).ToJsonString(), Caller());
        var metadata = ResultMetadata(Parse(await initial.Content.ReadAsStringAsync(), false), Completions, false);
        var follow = Request(Completions, false, "When is it due?");
        SetOptions(follow, Completions, new JsonObject { ["continuation"] = metadata["continuation"]!.DeepClone() });
        foreach (var caller in new[] { Caller(OtherUser), Caller(User, OtherTenant) })
        {
            using var invalid = await host.PostAsync(Completions, follow.ToJsonString(), caller);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        SetOptions(follow, Completions, new JsonObject { ["continuation"] = "unprotected-graph-id" });
        using var tampered = await host.PostAsync(Completions, follow.ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        using var appOnly = await host.PostAsync(Completions, Request(Completions, false).ToJsonString(), Caller(appOnly: true));
        Assert.Equal(HttpStatusCode.Forbidden, appOnly.StatusCode);
        using var anonymous = await host.PostAsync(Completions, Request(Completions, false).ToJsonString(), ("x-copilot-key", "not-delegated"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(2, graph.Calls.Count);
        Assert.Single(graph.Tokens);

        using var other = await host.PostAsync(Completions, Request(Completions, false).ToJsonString(), Caller(OtherUser));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal($"Bearer graph-token-{Tenant}-{OtherUser}", graph.Calls.Last().Auth);
    }

    [Theory]
    [InlineData(Completions)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(ApiChat)]
    public async Task Rejects_tools_attachments_and_empty_text_before_token_acquisition(string route)
    {
        var graph = new Graph();
        await using var host = await StartAsync(graph);
        var tools = Request(route, false);
        tools["tool_choice"] = "required";
        tools["toolChoice"] = "required";
        if (route == Messages) tools["tool_choice"] = new JsonObject { ["type"] = "any" };
        using var unsupported = await host.PostAsync(route, tools.ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        var attachment = Request(route, false);
        const string image = "https://example.test/image.png";
        if (route == Responses)
            attachment["input"] = JsonNode.Parse($$"""[{"type":"message","role":"user","content":[{"type":"input_image","image_url":"{{image}}"}]}]""");
        else if (route == ApiChat)
            attachment["messages"]![0]!["parts"]!.AsArray().Add(JsonNode.Parse($$"""{"type":"file","mediaType":"image/png","url":"{{image}}"}"""));
        else
            attachment["messages"]![0]!["content"] = JsonNode.Parse(route == Completions
                ? $$$"""[{"type":"image_url","image_url":{"url":"{{{image}}}"}}]"""
                : $$$"""[{"type":"image","source":{"type":"url","url":"{{{image}}}"}}]""");
        using var nonText = await host.PostAsync(route, attachment.ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nonText.StatusCode);
        using var empty = await host.PostAsync(route, Request(route, false, "   ").ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Empty(graph.Calls);
        Assert.Empty(graph.Tokens);
    }

    [Fact]
    public async Task Opt_in_advertises_the_model_only_in_the_enabled_Entra_host()
    {
        var graph = new Graph();
        await using var disabled = await StartAsync(graph, enabled: false);
        await using var enabled = await StartAsync(graph);
        await using var byok = await FixtureHost.StartAsync();
        using var off = await disabled.GetAsync("/v1/models", Caller());
        using var on = await enabled.GetAsync("/v1/models", Caller());
        using var noKeyModel = await byok.GetAsync("/v1/models");
        Assert.DoesNotContain(Model, await off.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Model, await noKeyModel.Content.ReadAsStringAsync());
        var models = JsonNode.Parse(await on.Content.ReadAsStringAsync())!["data"]!.AsArray();
        var copilot = Assert.Single(models, model => (string?)model?["id"] == Model)!;
        Assert.Equal("language", (string?)copilot["type"]);
        Assert.Empty(graph.Calls);
        Assert.Empty(graph.Tokens);
    }

    [Fact]
    public async Task Sanitizes_Graph_and_token_errors_and_never_completes_an_incomplete_stream()
    {
        var graph = new Graph();
        await using var host = await StartAsync(graph);
        graph.ConsentRequired = true;
        using var consent = await host.PostAsync(ApiChat, Request(ApiChat, true).ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.Forbidden, consent.StatusCode);
        Assert.DoesNotContain("tenant-private", await consent.Content.ReadAsStringAsync());
        Assert.Empty(graph.Calls);

        graph.ConsentRequired = false;
        graph.Failure = HttpStatusCode.Forbidden;
        using var denied = await host.PostAsync(Messages, Request(Messages, false).ToJsonString(), Caller());
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.DoesNotContain("tenant-private", await denied.Content.ReadAsStringAsync());

        graph.Failure = null;
        graph.Truncated = true;
        using var truncated = await host.PostAsync(ApiChat, Request(ApiChat, true).ToJsonString(), Caller());
        var events = Parse(await truncated.Content.ReadAsStringAsync(), true);
        Assert.Contains(events, e => (string?)e["type"] == "error");
        Assert.DoesNotContain(events, e => (string?)e["type"] == "finish");
    }

    [Fact]
    public async Task Cancellation_reaches_the_Graph_request()
    {
        var graph = new Graph { WaitForCancellation = true };
        await using var host = await StartAsync(graph);
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiChat)
        { Content = new StringContent(Request(ApiChat, true).ToJsonString(), Encoding.UTF8, "application/json") };
        var (name, value) = Caller();
        request.Headers.TryAddWithoutValidation(name, value);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = host.Client.SendAsync(request, cancellation.Token);
        await graph.StreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        await graph.StreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task<FixtureHost> StartAsync(Graph graph, bool enabled = true) => FixtureHost.StartAsync(
        configureHost: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AzureAd:TenantId"] = Tenant, ["AzureAd:ClientId"] = User });
            EntraGatewayAuth.Add(builder.Services, builder.Configuration.GetSection("AzureAd"), enableCopilot: enabled);
            builder.Services.AddAuthentication("copilot-fixture").AddScheme<AuthenticationSchemeOptions, CallerAuth>("copilot-fixture", null);
            if (!enabled) return;
            var proxy = DispatchProxy.Create<ITokenAcquisition, TokenAcquisition>();
            ((TokenAcquisition)(object)proxy).Graph = graph;
            builder.Services.Replace(ServiceDescriptor.Singleton(proxy));
            builder.Services.Replace(ServiceDescriptor.Singleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()));
            builder.Services.AddHttpClient("copilot").ConfigurePrimaryHttpMessageHandler(() => new GraphHandler(graph));
        }, authorization: EntraGatewayAuth.Access);

    private static (string, string) Caller(string user = User, string tenant = Tenant, bool appOnly = false)
        => ("Authorization", $"Bearer {tenant}:{user}:{(appOnly ? "app" : "user")}");

    private sealed class CallerAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var parts = Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.Ordinal).Split(':');
            if (parts.Length != 3) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("tid", parts[0]), new("oid", parts[1]) };
            if (parts[2] == "user") claims.Add(new("scp", "access_as_user"));
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    public class TokenAcquisition : DispatchProxy
    {
        internal Graph Graph { get; set; } = null!;
        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal("GetAccessTokenForUserAsync", method?.Name);
            Assert.Equal(new[] { "Sites.Read.All", "Mail.Read", "People.Read.All", "OnlineMeetingTranscript.Read.All", "Chat.Read", "ChannelMessage.Read.All", "ExternalItem.Read.All" },
                Assert.Single(args!.OfType<IEnumerable<string>>()));
            Assert.Contains("Bearer", args!);
            var user = Assert.Single(args!.OfType<ClaimsPrincipal>());
            var token = $"graph-token-{user.FindFirstValue("tid")}-{user.FindFirstValue("oid")}";
            Graph.Tokens.Enqueue(token);
            return Graph.ConsentRequired ? Task.FromException<string>(new MsalUiRequiredException("consent_required", "tenant-private")) : Task.FromResult(token);
        }
    }

    internal sealed class Graph
    {
        public readonly ConcurrentQueue<(string Path, JsonNode Body, string? Auth)> Calls = new();
        public readonly ConcurrentQueue<string> Tokens = new();
        public readonly TaskCompletionSource StreamStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource StreamCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WaitForCancellation { get; init; }
        public bool ConsentRequired { get; set; }
        public bool Truncated { get; set; }
        public bool FinalEventAtEof { get; init; }
        public bool DifferentEcho { get; init; }
        public string? Tail { get; init; }
        public HttpStatusCode? Failure { get; set; }
    }

    private sealed class GraphHandler(Graph graph) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.False(request.Headers.Contains("x-copilot-key"));
            var path = request.RequestUri.AbsolutePath;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            graph.Calls.Enqueue((path, body, request.Headers.Authorization?.ToString()));
            if (path == Base) return FixtureHost.Json($$"""{"id":"{{GraphId}}"}""");
            if (graph.Failure is { } status) return FixtureHost.Json("""{"error":{"message":"tenant-private"}}""", status);
            var prompt = (string)body["message"]!["text"]!;
            var follow = prompt == "When is it due?";
            Assert.StartsWith($"{Base}/fixture%2F123/", path);
            if (graph.WaitForCancellation)
            {
                graph.StreamStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { graph.StreamCancelled.TrySetResult(); }
            }
            var first = follow ? "Follow-up" : "Grounded";
            var answer = first + " answer";
            var id = follow ? "assistant-2" : "assistant-1";
            var result = Snapshot(follow ? 2 : 1, new { id = "user", text = graph.DifferentEcho ? "Graph-normalized prompt" : prompt }, new
            {
                id, text = answer, attributions = new[]
                {
                    new { seeMoreWebUrl = SourceUrl, providerDisplayName = "", raw = "private-attribution-data" },
                    new { seeMoreWebUrl = SourceUrl, providerDisplayName = "Project plan", raw = "private-attribution-data" },
                    new { seeMoreWebUrl = "javascript:alert(1)", providerDisplayName = "unsafe", raw = "private-attribution-data" }
                }
            });
            var partial = Snapshot(0, new { id, text = first });
            if (graph.Tail is { } tail && path.EndsWith("/chatOverStream", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent($"data: {partial}\r\n\r\n{tail}", Encoding.UTF8, "text/event-stream") };
            if (graph.FinalEventAtEof && path.EndsWith("/chatOverStream", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent($"data: {partial}\r\nid:137\r\n\r\ndata: {Snapshot(0)}\r\nid:141\r\n\r\ndata: {result}\r\nid:142", Encoding.UTF8, "text/event-stream") };
            return path.EndsWith("/chatOverStream", StringComparison.Ordinal)
                ? graph.Truncated ? FixtureHost.Sse(partial) : FixtureHost.Sse(Snapshot(0), Snapshot(0, new { text = prompt }),
                    Snapshot(0, new { id = "assistant-1", text = follow ? "Grounded answer" : prompt }), partial, partial, result, "[DONE]")
                : FixtureHost.Json(result);
        }
    }

    private static string Snapshot(int turnCount, params object[] messages)
        => System.Text.Json.JsonSerializer.Serialize(new { id = GraphId, turnCount, state = "active", messages });

    private static JsonObject Request(string route, bool stream, string prompt = "Find the plan")
    {
        var value = new JsonObject { ["model"] = Model, ["stream"] = stream };
        if (route == Responses) { value["input"] = prompt; return value; }
        var message = new JsonObject { ["role"] = "user" };
        if (route == ApiChat)
        {
            message["id"] = "u";
            message["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt });
        }
        else message["content"] = prompt;
        value["messages"] = new JsonArray(message);
        if (route == Messages) value["max_tokens"] = 128;
        return value;
    }

    private static void SetOptions(JsonObject request, string route, JsonObject options)
    {
        if (route == ApiChat) request["providerMetadata"] = new JsonObject { ["copilot"] = options };
        else request["copilot"] = options;
    }

    private static JsonNode[] Parse(string body, bool stream) => stream ? body.Split('\n')
        .Where(line => line.StartsWith("data: ", StringComparison.Ordinal) && line.TrimEnd() != "data: [DONE]")
        .Select(line => JsonNode.Parse(line[6..])!).ToArray() : [JsonNode.Parse(body)!];

    private static JsonNode ResultMetadata(JsonNode[] events, string route, bool stream) => (route, stream) switch
    {
        (ApiChat, _) => events.Last()["messageMetadata"]!["providerMetadata"]!["copilot"]!,
        (Messages, _) => events.Last()["metadata"]!["copilot"]!,
        (Responses, true) => events.Last()["response"]!["copilot"]!,
        _ => events.Last()["copilot"]!
    };

    private static JsonNode Creation(JsonNode[] events, string route, bool stream) => (route, stream) switch
    {
        (ApiChat, _) => Assert.Single(events, e => (string?)e["type"] == "tool-output-available"),
        (Responses, true) => Assert.Single(events, e => e["response"]?["streaik_copilot_activity"] is not null)["response"]!["streaik_copilot_activity"]!,
        (Messages, true) => Assert.Single(events, e => e["message"]?["streaik_copilot_activity"] is not null)["message"]!["streaik_copilot_activity"]!,
        _ => Assert.Single(events, e => e["streaik_copilot_activity"] is not null)["streaik_copilot_activity"]!
    };

    private static string? Text(JsonNode[] events, string route, bool stream) => stream ? string.Concat(events.Select(item => route switch
    {
        Completions => (string?)item["choices"]?[0]?["delta"]?["content"],
        Messages when (string?)item["type"] == "content_block_delta" => (string?)item["delta"]?["text"],
        Responses when (string?)item["type"] == "response.output_text.delta" => (string?)item["delta"],
        ApiChat when (string?)item["type"] == "text-delta" => (string?)item["delta"],
        _ => null
    })) : route switch
    {
        Completions => (string?)events[0]["choices"]?[0]?["message"]?["content"],
        Messages => (string?)events[0]["content"]?[0]?["text"],
        _ => (string?)events[0]["output"]?[0]?["content"]?[0]?["text"]
    };
}
