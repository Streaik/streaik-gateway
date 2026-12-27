using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class BrowserUseTests
{
    private const string Root = "/api/v4/";
    private const string Session = "be0306d2-0b7a-47a0-9ae0-e10d93dda8c4";
    private const string Workspace = "b131b5fc-97b0-4cba-a4e6-6f182c9b4785";
    private const string Browser = "67b06d03-ceb0-440d-af32-42e32af3c1ee";
    private const string Upload = "568516b3-c351-44a4-93c3-01ff1d1a422f";
    private const string First = "a3f3ab95-3b01-47e9-848a-c602b47aa296";
    private const string Second = "c87f45c4-8de3-49b3-8d92-f77a328bbaa3";
    private const string Started = "2026-12-10T08:00:00Z";
    private const string Changed = "2026-12-10T08:00:05Z";
    private static readonly (string, string) Key = ("X-BrowserUse-Key", "bu_fixture_only");

    [Fact]
    public async Task CatalogUsesShortNamesWithoutChangingAgentModelIds()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var response = await host.GetAsync("/v1/models", Key);
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var (id, name) in new[] { ("browseruse/agent", "Project default"), ("browseruse/bu-4.0", "bu-4.0") })
        {
            var row = Assert.Single(catalog, item => (string?)item?["id"] == id)!;
            Assert.Equal(name, (string?)row["name"]);
            Assert.Equal("language", (string?)row["type"]);
            Assert.Equal("agent", (string?)Assert.Single(row["tags"]!.AsArray()));
        }
    }

    [Fact]
    public async Task ResponsesPreservesNativeOptionsStructuredOutputAndCost()
    {
        await using var host = await Start(request => Reply(request, First));
        using var reply = await host.PostAsync("/v1/responses", """
            {"model":"browseruse/bu-4.0","input":"Read the public report",
                "modelParams":{"thinkingConfig":{"thinkingLevel":"high"},"extra":null},"browserSettings":{"record":false,"networkPolicyId":null},
                "outputSchema":{"type":"object","properties":{"ok":{"type":"boolean"}}},"maxCostUsd":"0.30",
                "futureOption":[1,null,{}],"task":"ignored","X-Browser-Use-API-Key":"wrong"}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(reply))!;
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(10, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(0.123456m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
        var metadata = result["providerMetadata"]!["browseruse"]!;
        Assert.True((bool?)metadata["raw"]!["output"]!["ok"]);
        Assert.True((bool?)metadata["raw"]!["future"]!["enabled"]);
        Assert.Null(metadata["raw"]!["apiKey"]);
        Assert.Contains("{\"ok\":true}", (string?)result["output"]![1]!["content"]![0]!["text"]);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("bu_fixture_only", create.Headers["X-Browser-Use-API-Key"]);
        Assert.False(create.Headers.ContainsKey("Authorization"));
        Assert.Equal("Read the public report", (string?)create.Body!["task"]);
        Assert.Equal("bu-4.0", (string?)create.Body["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"thinkingConfig":{"thinkingLevel":"high"},"extra":null}"""), create.Body["modelParams"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"record":false,"networkPolicyId":null}"""), create.Body["browserSettings"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[1,null,{}]"), create.Body["futureOption"]));
        Assert.Equal("0.30", (string?)create.Body["maxCostUsd"]);
        Assert.False(create.Body.AsObject().ContainsKey("providerOptions"));
        Assert.False(create.Body.AsObject().ContainsKey("X-Browser-Use-API-Key"));
        Assert.Single(host.Requests, request => request.Path == $"{Root}runs/{First}");
    }

    [Fact]
    public async Task ChatStreamsToolsAndArtifactsAndReplaysReceiptAcrossHosts()
    {
        var protection = new EphemeralDataProtectionProvider();
        JsonObject saved;
        await using (var first = await Start(request => Reply(request, First), protection))
        {
            using var response = await first.PostAsync("/api/chat", """
                {"model":"browseruse/agent","providerMetadata":{"browseruse":{"keepAlive":null,"modelParams":{}}},"messages":[
                    {"id":"u","role":"user","parts":[{"type":"text","text":"Find the public report"}]}]}
                """, Key);
            var wire = await GatewayTests.Success(response);
            var parts = GatewayTests.StreamParts(wire).ToArray();
            Assert.True(parts.Any(part => Is(part, "tool-input-available") && (string?)part["toolName"] == "browseruse_session"), wire);
            var start = Assert.Single(parts, part => Is(part, "tool-input-available") && (string?)part["toolName"] == "browseruse_session");
            var result = Assert.Single(parts, part => Is(part, "tool-output-available") && JsonNode.DeepEquals(start["toolCallId"], part["toolCallId"]));
            Assert.True((bool?)start["providerExecuted"]);
            Assert.True((bool?)result["providerExecuted"]);
            Assert.Equal(Session, (string?)result["output"]!["sessionId"]);
            Assert.NotEmpty((string)result["output"]!["receipt"]!);
            Assert.Single(parts, part => Is(part, "tool-input-available") && (string?)part["toolName"] == "navigate");
            Assert.DoesNotContain(parts, part => Is(part, "tool-approval-request"));
            Assert.Contains(parts, part => Is(part, "file") && (string?)part["mediaType"] == "image/png" && (string?)part["filename"] == "shot.png");
            Assert.Contains(parts, part => Is(part, "file") && (string?)part["filename"] == "report.pdf");
            Assert.DoesNotContain(parts, part => Is(part, "file") && (string?)part["filename"] == "old.txt");
            Assert.Contains(first.Requests, request => request.Path.StartsWith($"{Root}browsers/{Browser}/downloads?", StringComparison.Ordinal));
            Assert.DoesNotContain(first.Requests, request => request.Path.StartsWith($"{Root}browsers/{Session}/", StringComparison.Ordinal));
            Assert.Contains(first.Requests, request => request.Path.Contains("after=5&", StringComparison.Ordinal));
            Assert.Contains(first.Requests, request => request.Path.Contains("cursor=page%2B2", StringComparison.Ordinal));
            var body = Assert.Single(first.Requests, request => request.Method == "POST").Body!.AsObject();
            Assert.False(body.ContainsKey("model"));
            Assert.True(body.ContainsKey("keepAlive"));
            Assert.Null(body["keepAlive"]);
            Assert.Empty(body["modelParams"]!.AsObject());
            saved = new() { ["type"] = "dynamic-tool", ["toolName"] = "browseruse_session", ["providerExecuted"] = true,
                ["state"] = "output-available", ["toolCallId"] = start["toolCallId"]!.DeepClone(), ["output"] = result["output"]!.DeepClone() };
        }

        await using var second = await Start(request => Reply(request, Second), protection);
        var next = JsonNode.Parse("""
            {"model":"browseruse/agent","messages":[{"id":"a","role":"assistant","parts":[]},
            {"id":"u2","role":"user","parts":[{"type":"text","text":"Summarize it"}]}]}
            """)!;
        next["messages"]![0]!["parts"]!.AsArray().Add(saved);
        using var wrongKey = await second.PostAsync("/api/chat", next.ToJsonString(), (Key.Item1, "bu_other_fixture"));
        var wrongWire = await wrongKey.Content.ReadAsStringAsync();
        Assert.True(wrongKey.StatusCode == HttpStatusCode.Forbidden || wrongWire.Contains("Invalid or unavailable Browser Use session receipt", StringComparison.Ordinal));
        Assert.Empty(second.Requests);
        var tampered = next.DeepClone();
        tampered["messages"]![0]!["parts"]![0]!["output"]!["sessionId"] = Browser;
        using var forged = await second.PostAsync("/api/chat", tampered.ToJsonString(), Key);
        Assert.True(forged.StatusCode == HttpStatusCode.Forbidden || (await forged.Content.ReadAsStringAsync()).Contains("Invalid or unavailable Browser Use session receipt", StringComparison.Ordinal));
        Assert.Empty(second.Requests);
        using var resumed = await second.PostAsync("/api/chat", next.ToJsonString(), Key);
        Assert.Contains("tool-output-available", await GatewayTests.Success(resumed));
        var run = Assert.Single(second.Requests, request => request.Method == "POST");
        Assert.Equal("Summarize it", (string?)run.Body!["task"]);
        Assert.Equal(Session, (string?)run.Body["sessionId"]);
    }

    [Fact]
    public async Task InlineWorkspaceUploadUsesSeparateClientAndAttachesReservedId()
    {
        await using var host = await Start(request => request.Path switch
        {
            Root + "workspaces" => Json(new { id = Workspace }),
            Root + "workspaces/" + Workspace + "/files/upload" => Json(new { files = new[] { new {
                name = (string?)request.Body!["files"]![0]!["name"], id = Upload, uploadUrl = "https://uploads.example.test/upload?signature=signed"
            } } }),
            "/upload?signature=signed" => new(HttpStatusCode.OK),
            _ => Reply(request, First)
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"browseruse/agent","input":[{"role":"user","content":[{"type":"input_text","text":"Read this file"},
                {"type":"input_file","filename":"report.txt","file_data":"data:text/plain;base64,aGVsbG8="}]}]}
            """, Key);
        await GatewayTests.Success(response);
        var reserve = Assert.Single(host.Requests, request => request.Path.EndsWith("/files/upload", StringComparison.Ordinal));
        Assert.EndsWith("-report.txt", (string?)reserve.Body!["files"]![0]!["name"]);
        Assert.Equal(5, (int?)reserve.Body["files"]![0]!["size"]);
        Assert.Equal("text/plain", (string?)reserve.Body["files"]![0]!["contentType"]);
        Assert.False((bool?)reserve.Body["allowOverrides"]);
        var put = Assert.Single(host.Requests, request => request.Method == "PUT");
        Assert.Equal("uploads.example.test", put.Host);
        Assert.Equal("hello", put.RawBody);
        Assert.False(put.Headers.ContainsKey("X-Browser-Use-API-Key"));
        Assert.False(put.Headers.ContainsKey("Authorization"));
        var create = Assert.Single(host.Requests, request => request.Path == Root + "runs");
        Assert.Equal(Workspace, (string?)create.Body!["workspaceId"]);
        Assert.Equal(Upload, (string?)Assert.Single(create.Body["attachedFileIds"]!.AsArray()));
    }

    [Theory]
    [InlineData("/v1/responses", "\"input\":\"Read\"")]
    [InlineData("/v1/messages", "\"max_tokens\":64,\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}]")]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"Read\"}]")]
    public async Task NativeRoutesForwardFlatFieldsWithoutReadingRetiredEnvelopes(string route, string input)
    {
        await using var host = await Start(request => Reply(request, First));
        using var response = await host.PostAsync(route, """
            {"model":"browseruse/agent","keepAlive":240,"CaseSensitiveOption":null,
                "providerOptions":{"browseruse":{"keepAlive":1}},
                "browseruse":{"keepAlive":2},"providerMetadata":{"browseruse":{"keepAlive":3}},
            """ + input + "}", Key);
        Assert.Contains("browseruse", await GatewayTests.Success(response));
        var body = Assert.Single(host.Requests, request => request.Path == Root + "runs").Body!.AsObject();
        Assert.Equal(240, (int?)body["keepAlive"]);
        Assert.True(body.ContainsKey("CaseSensitiveOption"));
        Assert.Null(body["CaseSensitiveOption"]);
        Assert.DoesNotContain(body, property => property.Key is "providerOptions" or "providerMetadata" or "browseruse");
    }

    [Fact]
    public async Task StatusFailureCancelsOnlyTheRunCreatedByThisRequest()
    {
        await using var host = await Start(request => request.Path.EndsWith("/status", StringComparison.Ordinal)
            ? FixtureHost.Json("{}", HttpStatusCode.BadGateway) : request.Path.EndsWith("/cancel", StringComparison.Ordinal)
                ? Json(new { status = "cancelled" }) : Reply(request, First));
        using var response = await host.PostAsync("/v1/responses", """{"model":"browseruse/agent","input":"Read"}""", Key);
        Assert.False(response.IsSuccessStatusCode);
        var cancel = Assert.Single(host.Requests, request => request.Path.EndsWith("/cancel", StringComparison.Ordinal));
        Assert.Equal($"{Root}runs/{First}/cancel", cancel.Path);
        Assert.Equal("POST", cancel.Method);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, IDataProtectionProvider? protection = null)
        => FixtureHost.StartAsync(reply, configure: services =>
        {
            services.AddBrowserUse().AddStreaikReferences();
            if (protection is not null) services.AddSingleton(protection);
        }, additionalHttpClients: ["browseruse", "browseruse-uploads"]);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request, string run)
        => request.Path switch
        {
            Root + "runs" => Json(new { id = run, status = "queued", model = "bu-4.0", sessionId = Session, workspaceId = Workspace }),
            var path when path == $"{Root}runs/{run}/status" => Json(new { status = "completed" }),
            var path when path.StartsWith($"{Root}runs/{run}/events?after=0&", StringComparison.Ordinal) => Json(new { events = new[]
            {
                Event(run, 1, "browser.ready", new { browser_session_id = Browser, live_view_url = "https://private.example.test" }),
                Event(run, 2, "core.event", new { part = new { type = "tool", tool = "navigate", state = new { status = "completed", callID = "call-one", output = "ok" } } })
            }, nextAfter = 5, hasMore = true }),
            var path when path.StartsWith($"{Root}runs/{run}/events?after=5&", StringComparison.Ordinal) => Json(new { events = new[]
            {
                Event(run, 2, "core.event", new { }),
                Event(run, 6, "core.event", new { part = new { type = "tool", tool = "navigate", state = new { status = "completed", callID = "call-one" } } })
            }, nextAfter = 6, hasMore = false }),
            var path when path == $"{Root}runs/{run}" => Json(new { id = run, sessionId = Session, workspaceId = Workspace, status = "completed", model = "bu-4.0",
                totalInputTokens = 7, totalOutputTokens = 3, totalCostUsd = "0.123456", result = "Fallback", output = new { ok = true },
                createdAt = Started, updatedAt = Changed, apiKey = Key.Item2, future = new { enabled = true } }),
            var path when path.StartsWith($"{Root}workspaces/{Workspace}/files?", StringComparison.Ordinal) && !path.Contains("cursor=", StringComparison.Ordinal)
                => Json(new { files = new[] { File("outputs/shot.png"), File("outputs/old.txt", "2026-12-10T07:59:00Z") }, nextCursor = "page+2", hasMore = true }),
            var path when path.StartsWith($"{Root}workspaces/{Workspace}/files?", StringComparison.Ordinal) => Json(new { files = new[] { File("outputs/details.csv") } }),
            var path when path.StartsWith($"{Root}browsers/{Browser}/downloads?", StringComparison.Ordinal) => Json(new { files = new[] { File("report.pdf") } }),
            _ => throw new InvalidOperationException($"Unexpected Browser Use fixture path: {request.Path}")
        };

    private static object Event(string run, int id, string type, object data) => new { runId = run, id, type, ts = Started, data };
    private static object File(string path, string modified = Changed) => new { path, size = 5, lastModified = modified, url = $"https://files.example.test/{path}?signature=signed" };
    private static bool Is(JsonNode part, string type) => (string?)part["type"] == type;
    private static HttpResponseMessage Json(object body) => FixtureHost.Json(JsonSerializer.Serialize(body));
}
