using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class OpenAIVideoReadTests
{
    private const string Model = "openai/video-fixture";
    private const string Data = "data:video/mp4;base64,YWJj";
    private const string FileId = "file-video_fixture";
    private static readonly (string, string) Key = ("X-OpenAI-Key", "fixture-key");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uploads_once_returns_the_reference_and_reuses_it_on_a_fresh_gateway(bool compatibility)
    {
        var path = compatibility ? "/api/chat" : "/v1/responses";
        JsonNode receipt;
        await using (var gateway = await FixtureHost.StartAsync(request => request.Path == "/v1/files"
            ? FixtureHost.Json($$"""{"id":"{{FileId}}"}""") : FixtureHost.Reply(request)))
        {
            var request = Request(compatibility, "server", false, duplicate: true);
            using var response = await gateway.PostAsync(path, request.ToJsonString(), Key);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            var uploads = Assert.Single(gateway.Requests, item => item.Path == "/v1/files");
            Assert.Equal("POST", uploads.Method);
            Assert.Equal("Bearer fixture-key", uploads.Headers["Authorization"]);
            Assert.Contains("user_data", uploads.RawBody);
            Assert.Contains("video/mp4", uploads.RawBody);
            Assert.Contains("fixture.mp4", uploads.RawBody);
            var upstream = Assert.Single(gateway.Requests, item => item.Path == "/v1/responses");
            Assert.Equal("server", (string?)Assert.Single(upstream.Body!["tools"]!.AsArray())!["execution"]);
            Assert.Equal(2, upstream.Body["input"]![0]!["content"]!.AsArray().Count(part => (string?)part?["file_id"] == FileId && (string?)part?["type"] == "input_video_reference"));
            Assert.DoesNotContain(Data, upstream.RawBody);
            if (compatibility)
            {
                var frames = Frames(body);
                var call = Assert.Single(frames, frame => (string?)frame["toolName"] == "upload_video");
                var result = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available" && (string?)frame["toolCallId"] == (string?)call["toolCallId"]);
                Assert.True((bool?)call["providerExecuted"]);
                receipt = result["output"]!["structuredContent"]!;
            }
            else
            {
                var completed = Assert.Single(Frames(body), frame => (string?)frame["type"] == "response.completed");
                var native = Assert.Single(completed["response"]!["output"]!.AsArray(), item => (string?)item?["name"] == "upload_video");
                Assert.Equal("mcp_call", (string?)native!["type"]);
                receipt = JsonNode.Parse((string)native["output"]!)!["structuredContent"]!;
            }
            Assert.Equal(FileId, (string?)receipt["file_id"]);
            Assert.Equal("server", (string?)receipt["execution"]);
        }

        await using var fresh = await FixtureHost.StartAsync();
        using var next = await fresh.PostAsync(path, Request(compatibility, "server", true, receipt).ToJsonString(), Key);
        Assert.True(next.IsSuccessStatusCode, await next.Content.ReadAsStringAsync());
        Assert.DoesNotContain(fresh.Requests, request => request.Path == "/v1/files");
        var replay = Assert.Single(fresh.Requests, item => item.Path == "/v1/responses");
        Assert.Equal(FileId, (string?)replay.Body!["input"]![0]!["content"]![0]!["file_id"]);
        Assert.DoesNotContain("upload_video", replay.RawBody);
    }

    [Theory]
    [InlineData(false, "client", true)]
    [InlineData(true, "client", true)]
    [InlineData(false, "client", false)]
    [InlineData(true, "client", false)]
    [InlineData(false, "unspecified", false)]
    [InlineData(true, "unspecified", false)]
    [InlineData(false, null, false)]
    [InlineData(true, null, false)]
    public async Task Never_uploads_without_explicit_server_execution(bool compatibility, string? mode, bool localReference)
    {
        await using var gateway = await FixtureHost.StartAsync();
        var reference = localReference ? JsonNode.Parse("""{"type":"input_video_reference","execution":"client","video_id":"video_fixture"}""") : null;
        using var response = await gateway.PostAsync(compatibility ? "/api/chat" : "/v1/responses", Request(compatibility, mode, localReference, reference).ToJsonString(), Key);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(gateway.Requests, request => request.Path == "/v1/files");
        Assert.DoesNotContain("upload_video", wire);
        if (mode == "client" && !localReference)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.DoesNotContain(gateway.Requests, request => request.Path == "/v1/responses");
        }
        if (localReference)
        {
            var upstream = Assert.Single(gateway.Requests, item => item.Path == "/v1/responses");
            Assert.Equal("video_fixture", (string?)upstream.Body!["input"]![0]!["content"]![0]!["video_id"]);
            Assert.DoesNotContain(Data, upstream.RawBody);
        }
    }

    [Fact]
    public async Task Compatibility_replays_client_calls_and_results_in_native_order()
    {
        const string reasoning = """{"type":"reasoning","id":"rs_video","summary":[],"encrypted_content":"opaque-video"}""";
        const string metadata = """{"type":"video_metadata_call","id":"vmc_1","call_id":"meta_1","execution":"client","video_id":"video_fixture"}""";
        const string read = """{"type":"video_read_call","id":"vrc_1","call_id":"read_1","status":"completed","video_id":"video_fixture","start_seconds":1,"end_seconds":2,"modalities":["frames"],"frames":{"fps":2,"crop":{"x":0,"y":0,"width":10,"height":10}},"compression":0.05}""";
        var reply = $$$"""{"type":"response.completed","sequence_number":1,"response":{"id":"resp_video","model":"video-fixture","created_at":1,"status":"completed","output":[{{{reasoning}}},{{{metadata}}},{{{read}}}]}}""";
        var reference = JsonNode.Parse("""{"type":"input_video_reference","execution":"client","video_id":"video_fixture"}""")!;
        var request = Request(true, "client", true, reference);
        var saved = new JsonArray();
        await using (var gateway = await FixtureHost.StartAsync(_ => FixtureHost.Sse(reply)))
        {
            using var response = await gateway.PostAsync("/api/chat", request.ToJsonString(), Key);
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, content);
            var frames = Frames(content);
            var calls = frames.Where(frame => (string?)frame["type"] == "tool-input-available").ToArray();
            Assert.Equal(new[] { "meta_1", "read_1" }, calls.Select(frame => (string?)frame["toolCallId"]));
            foreach (var frame in calls)
            {
                Assert.False((bool?)frame["providerExecuted"]);
                saved.Add(new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = frame["toolName"]!.DeepClone(), ["toolCallId"] = frame["toolCallId"]!.DeepClone(),
                    ["input"] = frame["input"]!.DeepClone(), ["callProviderMetadata"] = frame["providerMetadata"]!.DeepClone(), ["state"] = "output-available", ["output"] = "test diagnostic" });
            }
        }
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = saved });
        await using var fresh = await FixtureHost.StartAsync();
        using var continued = await fresh.PostAsync("/api/chat", request.ToJsonString(), Key);
        Assert.True(continued.IsSuccessStatusCode, await continued.Content.ReadAsStringAsync());
        var body = Assert.Single(fresh.Requests).Body!;
        Assert.False((bool?)body["store"]);
        var input = body["input"]!.AsArray();
        Assert.Equal(new[] { "reasoning", "video_metadata_call", "video_read_call", "video_metadata_call_output", "video_read_call_output" },
            input.Skip(1).Select(item => (string?)item?["type"]));
        Assert.Equal("opaque-video", (string?)input[1]!["encrypted_content"]);
        Assert.Equal(0.05, (double?)input[3]!["compression"]);
        Assert.Equal("client", (string?)input[3]!["execution"]);
        Assert.Equal("completed", (string?)input[5]!["status"]);
        Assert.Equal("test diagnostic", (string?)input[5]!["output"]);
    }

    private static JsonObject Request(bool compat, string? mode, bool useReference, JsonNode? reference = null, bool duplicate = false)
    {
        var tool = mode is null ? null : new JsonObject { ["type"] = "video_read" };
        if (tool is not null && mode != "unspecified") tool["execution"] = mode;
        var body = new JsonObject { ["model"] = Model, ["stream"] = true };
        if (compat)
        {
            var file = new JsonObject { ["type"] = "file", ["url"] = useReference ? "" : Data, ["mediaType"] = "video/mp4", ["filename"] = "fixture.mp4" };
            if (useReference) file["providerReference"] = new JsonObject { ["openai"] = reference?["file_id"]?.DeepClone() ?? reference?["video_id"]?.DeepClone() };
            var parts = new JsonArray(file, new JsonObject { ["type"] = "text", ["text"] = "Describe it" });
            if (duplicate) parts.Add(file.DeepClone());
            body["messages"] = new JsonArray(new JsonObject { ["id"] = "video-user", ["role"] = "user", ["parts"] = parts });
            if (tool is not null) body["providerMetadata"] = new JsonObject { ["openai"] = new JsonObject { ["tools"] = new JsonArray(tool) } };
        }
        else
        {
            var file = useReference ? reference!.DeepClone() : new JsonObject { ["type"] = "input_file", ["file_data"] = Data, ["filename"] = "fixture.mp4" };
            var content = new JsonArray(file, new JsonObject { ["type"] = "input_text", ["text"] = "Describe it" });
            if (duplicate) content.Add(file.DeepClone());
            body["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content });
            if (tool is not null) body["tools"] = new JsonArray(tool);
        }
        return body;
    }

    private static JsonNode[] Frames(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
}
