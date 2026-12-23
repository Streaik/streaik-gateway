using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class RushTests
{
    private static readonly (string, string) Key = ("X-Rush-Key", "rk_live_fixture");
    private static readonly (string, string) Org = ("X-Rush-Org", "acme");
    private const string Sessions = "/o/acme/sessions", Session = Sessions + "/sess_fixture";
    private const string Turn = "/o/acme/p/_/sessions/sess_fixture/turns/3f6c1e2a-8b4d-4c1e-9a7f-2d5b6e8c0a14";
    private const string TurnId = "3f6c1e2a-8b4d-4c1e-9a7f-2d5b6e8c0a14";
    private const string FileId = "6f1c0d2e-8a8e-4c55-9d2b-0f6f3f0a1b2c";

    [Fact]
    public async Task Discovery_requires_org_and_lists_exactly_the_three_static_harnesses()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var missing = await host.PostAsync("/v1/responses", """{"model":"rush/claude","input":"test"}""", Key);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var catalog = await host.GetAsync("/v1/models", Key, Org);
        var rush = (await Body(catalog))["data"]!.AsArray()
            .Where(item => ((string?)item?["id"])?.StartsWith("rush/", StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(new[] { "rush/claude", "rush/codex", "rush/opencode" }, rush.Select(item => (string)item!["id"]!).Order());
        Assert.All(rush, item => Assert.Equal("agent", (string?)item?["tags"]?[0]));
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Streams_queued_and_reconnected_sessions_without_duplicate_text_and_reports_artifacts_and_usage()
    {
        var streams = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("api.phoenix.so", request.Host);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Org.Item1));
            switch (request.Path)
            {
                case Sessions:
                    Assert.Equal("POST", request.Method);
                    Assert.Equal("claude", (string?)request.Body!["agent"]);
                    Assert.Equal("claude-fixture", (string?)request.Body["model"]);
                    Assert.Equal(3, request.Body.AsObject().Count);
                    return SessionJson("queued", accepted: true);
                case Session + "/events":
                    Assert.True(request.Stream);
                    if (++streams == 1) return Sse("event: status\ndata: {\"status\":\"queued\"}\n\n");
                    if (streams == 2) return Sse("""
                        event: message
                        id: e-1
                        data: {"type":"message","role":"assistant","content":"first answer"}

                        event: tool_use
                        id: e-2
                        data: {"type":"tool_use","tool":"Read","call_id":"call1","args":{"path":"report.txt"}}
                        """);
                    Assert.Equal("e-2", request.Headers["Last-Event-ID"]);
                    return Sse("""
                        event: message
                        id: e-1
                        data: {"type":"message","role":"assistant","content":"first answer"}

                        event: tool_result
                        id: e-3
                        data: {"type":"tool_result","tool":"Read","call_id":"call1","success":true,"output":"read it"}

                        event: done
                        data: {"status":"completed","output":"runtime log","result":{"text":"first answer"}}
                        """);
                case Session:
                    return SessionJson("completed", extra: """
                        ,"result":"first answer","input_tokens":10,"output_tokens":3,"cache_read_tokens":20,"cache_write_tokens":2,
                        "total_tokens":15,"reasoning_tokens":1,"total_cost_usd":0.01,"artifacts":[{"name":"report.txt","mime_type":"text/plain",
                        "url":"https://api.phoenix.so/o/acme/sessions/sess_fixture/artifacts/report.txt?expires=123&signature=fixture","url_expires_at":"2026-10-06T16:09:03Z"}]
                        """);
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"rush/claude","input":"hello","providerOptions":{"rush":{"model":"claude-fixture"}}}""", Key, Org);
        var body = await Body(response);
        var items = body["output"]!.AsArray();
        Assert.Single(items, item => (string?)item?["type"] == "message");
        Assert.Contains(items, item => (string?)item?["name"] == "rush_tool" && item!.ToJsonString().Contains("read it"));
        Assert.Contains(items, item => (string?)item?["name"] == "rush_artifact" && item!.ToJsonString().Contains("resource_link"));
        Assert.Equal("2026-10-06T16:09:03Z", (string?)body["providerMetadata"]?["rush"]?["artifacts"]?[0]?["url_expires_at"]);
        Assert.Equal(15, (int?)body["usage"]?["total_tokens"]);
        Assert.Equal(20, (int?)body["usage"]?["input_tokens_details"]?["cached_tokens"]);
        Assert.Equal(0.01m, (decimal?)body["providerMetadata"]?["rush"]?["usage"]?["total_cost_usd"]);
        Assert.Equal(0.01m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Large_attachments_are_put_to_storage_without_rush_credentials()
    {
        const int length = 3 * 1024 * 1024 + 1;
        await using var host = await Start(request =>
        {
            if (request.Host == "uploads.example.com")
            {
                Assert.Equal("PUT", request.Method);
                Assert.Equal("/rush-file?ticket=fixture", request.Path);
                Assert.Equal("text/plain", request.ContentType);
                Assert.Equal(length, request.ContentLength);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey(Key.Item1));
                Assert.False(request.Headers.ContainsKey(Org.Item1));
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            if (request.Path == "/o/acme/files")
            {
                Assert.Equal("large.txt", (string?)request.Body?["files"]?[0]?["name"]);
                Assert.Equal("text/plain", (string?)request.Body?["files"]?[0]?["mime_type"]);
                return FixtureHost.Json($$$"""
                    {"files":[{"id":"{{{FileId}}}","name":"large.txt","mime_type":"text/plain","upload_url":"https://uploads.example.com/rush-file?ticket=fixture"}]}
                    """, HttpStatusCode.Created);
            }
            Assert.Equal(Sessions, request.Path);
            Assert.Equal(FileId, (string?)request.Body?["input"]?[1]?["source"]?["file_id"]);
            return SessionJson("completed", accepted: true);
        });
        var data = Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('x', length)));
        using var response = await host.PostAsync("/v1/responses", $$$"""
            {"model":"rush/claude","input":[{"role":"user","content":[{"type":"input_text","text":"read"},
            {"type":"input_file","filename":"large.txt","file_data":"data:text/plain;base64,{{{data}}}"}]}]}
            """, Key, Org);
        Assert.Equal("completed", (string?)(await Body(response))["status"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Chat_completions_preserves_https_files_and_native_rush_file_ids()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Sessions, request.Path);
            Assert.Equal("https://example.com/note.txt", (string?)request.Body?["input"]?[1]?["source"]?["url"]);
            Assert.Equal(FileId, (string?)request.Body?["input"]?[2]?["source"]?["file_id"]);
            return SessionJson("completed", extra: ",\"result\":\"read files\"", accepted: true);
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"rush/claude","messages":[{"role":"user","content":[{"type":"text","text":"read"},
            {"type":"file","file":{"filename":"note.txt","file_url":"https://example.com/note.txt"}},
            {"type":"file","file":{"file_id":"{{{FileId}}}"}}]}]}
            """, Key, Org);
        Assert.Contains("read files", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Queued_follow_up_uses_its_turn_and_never_uses_the_previous_answer_or_cumulative_usage()
    {
        var reads = 0;
        await using var host = await Start(request => request.Path switch
        {
            Sessions => SessionJson("completed", extra: ",\"result\":\"previous answer\"", accepted: true),
            Session + "/messages" => Message(request),
            Turn when ++reads == 1 => FixtureHost.Json($$"""{"id":"{{TurnId}}","ordinal":null,"status":"queued","result":null}"""),
            Turn => FixtureHost.Json($$"""{"id":"{{TurnId}}","ordinal":2,"status":"completed","result":{"text":"next answer"},"input_tokens":7,"output_tokens":2,"total_cost_usd":0.02}"""),
            Session => SessionJson("completed", extra: ",\"result\":\"previous answer\",\"input_tokens\":100,\"total_tokens\":400,\"total_cost_usd\":5"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"rush/claude","input":"first"}""", Key, Org);
        var receipt = Receipt(await Body(first));
        var replay = new JsonObject { ["model"] = "rush/claude", ["input"] = new JsonArray(receipt.DeepClone(), JsonNode.Parse($$"""
            {"role":"user","content":[{"type":"input_text","text":"follow"},{"type":"input_image","image_url":"https://example.com/image.png"},
            {"type":"input_file","file_data":"data:text/plain;base64,SGVsbG8=","filename":"note.txt"},{"type":"input_file","file_id":"{{FileId}}"}]}
            """)) }.ToJsonString();
        using var otherOrg = await host.PostAsync("/v1/responses", replay, Key, (Org.Item1, "different"));
        Assert.Equal(HttpStatusCode.Forbidden, otherOrg.StatusCode);
        using var otherHarness = await host.PostAsync("/v1/responses", replay.Replace("rush/claude", "rush/codex"), Key, Org);
        Assert.Equal(HttpStatusCode.Forbidden, otherHarness.StatusCode);
        using var otherKey = await host.PostAsync("/v1/responses", replay, (Key.Item1, "rk_live_other"), Org);
        Assert.Equal(HttpStatusCode.Forbidden, otherKey.StatusCode);
        using var follow = await host.PostAsync("/v1/responses", replay, Key, Org);
        var body = await Body(follow);
        Assert.Contains("next answer", body.ToJsonString());
        Assert.DoesNotContain("previous answer", body.ToJsonString());
        Assert.Equal(7, (int?)body["usage"]?["input_tokens"]);
        Assert.Null(body["usage"]?["total_tokens"]);
        Assert.Equal(0.02m, (decimal?)body["providerMetadata"]?["rush"]?["usage"]?["total_cost_usd"]);
        Assert.Equal(2, reads);

        static HttpResponseMessage Message(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("POST", request.Method);
            Assert.Single(request.Body!.AsObject());
            var input = request.Body["input"]!.AsArray();
            Assert.Equal(new[] { "text", "image", "file", "file" }, input.Select(block => (string)block!["type"]!));
            Assert.Equal("url", (string?)input[1]?["source"]?["type"]);
            Assert.Equal("SGVsbG8=", (string?)input[2]?["source"]?["data"]);
            Assert.Equal(FileId, (string?)input[3]?["source"]?["file_id"]);
            return SessionJson("completed", extra: $$"""
                ,"turn":{"id":"{{TurnId}}","status":"queued"},"result":"previous answer"
                """, accepted: true);
        }
    }

    [Fact]
    public async Task Active_receipts_resume_without_a_post_and_existing_control_releases_parked_sandboxes()
    {
        await using var host = await Start(request => request.Path switch
        {
            Sessions => SessionJson("input_required", accepted: true),
            Session => SessionJson("completed", extra: ",\"result\":\"resumed answer\""),
            Session + "/cancel" when request.Method == "POST" && request.RawBody is null => SessionJson("completed", accepted: true),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"rush/claude","input":"wait"}""", Key, Org);
        var initial = await Body(first);
        Assert.Equal("requires_action", (string?)initial["incomplete_details"]?["reason"]);
        var replay = new JsonObject { ["model"] = "rush/claude", ["input"] = new JsonArray(Receipt(initial).DeepClone()) };
        using var resumed = await host.PostAsync("/v1/responses", replay.ToJsonString(), Key, Org);
        var final = await Body(resumed);
        Assert.Contains("resumed answer", final.ToJsonString());
        Assert.Equal(2, host.Requests.Count);
        var output = Receipt(final)["output"]!;
        var token = output is JsonValue value ? (string?)JsonNode.Parse(value.GetValue<string>())?["receipt"] : (string?)output["receipt"];
        using var cancelled = await host.PostAsync("/v1/responses", $$$$"""
            {"model":"rush/claude","rush":{"session_reference":"{{{{token}}}}","session_input":{"submission_id":"{{{{TurnId}}}}","cancel":true}}}
            """, Key, Org);
        Assert.True((bool?)((await Body(cancelled))["accepted"]));
    }

    [Theory]
    [InlineData("/api/chat", "\"providerMetadata\":{\"rush\":{\"model\":\"override\"}},\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}]")]
    [InlineData("/v1/chat/completions", "\"providerOptions\":{\"rush\":{\"model\":\"override\"}},\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]")]
    [InlineData("/v1/messages", "\"providerOptions\":{\"rush\":{\"model\":\"override\"}},\"max_tokens\":128,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]")]
    public async Task Existing_protocols_keep_scoped_options_and_protected_receipts(string route, string input)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Sessions, request.Path);
            Assert.Equal("override", (string?)request.Body!["model"]);
            Assert.Contains("hello", request.Body["input"]!.ToJsonString());
            return SessionJson("completed", harness: "opencode", extra: ",\"result\":\"routed answer\"", accepted: true);
        });
        using var response = await host.PostAsync(route, $$"""{"model":"rush/opencode",{{input}}}""", Key, Org);
        var body = await GatewayTests.Success(response);
        Assert.Contains("routed answer", body);
        Assert.Contains("rush_session", body);
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddRush().AddStreaikReferences(),
            additionalHttpClients: ["rush", "rush-uploads"], fixtureProviderSettings: false);

    private static HttpResponseMessage SessionJson(string status, string harness = "claude", string extra = "", bool accepted = false)
        => FixtureHost.Json($$"""{"execution_id":"sess_fixture","org_id":"acme","status":"{{status}}","harness":"{{harness}}"{{extra}}}""",
            accepted ? HttpStatusCode.Accepted : HttpStatusCode.OK);

    private static HttpResponseMessage Sse(string frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(frames.ReplaceLineEndings("\n").TrimEnd() + "\n\n", Encoding.UTF8, "text/event-stream") };

    private static JsonNode Receipt(JsonNode result) => result["output"]!.AsArray().Last(item => (string?)item?["name"] == "rush_session")!;
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
