using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Vercel.Security;

namespace Streaik.Gateway.Tests;

public sealed class AnthropicArtifactTests
{
    private const string Chat = "/api/chat";
    private const string Messages = "/v1/messages";
    private const string Files = "/v1/files/";
    private const string Excel = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string Csv = "\uFEFFid,city\r\n1,Utrecht\r\n";
    private const string Tool = """{"type":"server_tool_use","name":"bash_code_execution","id":"srvtoolu_test","input":{"command":"make report"}}""";
    private static readonly byte[] Report = [0x50, 0x4b, 0x03, 0x04, 0xFF];
    private static readonly (string, string)[] Headers = [("X-Anthropic-Key", "fixture-key"), ("anthropic-version", "2023-06-01"),
        ("anthropic-beta", "code-execution-2025-08-25")];

    [Theory]
    [InlineData(Chat, false, false)]
    [InlineData(Chat, true, false)]
    [InlineData(Messages, false, false)]
    [InlineData(Messages, true, false)]
    [InlineData(Chat, false, true)]
    [InlineData(Messages, false, true)]
    public async Task Memory_and_deferred_bash_resume_the_same_container_and_deliver_a_document(string route, bool failed, bool skills)
    {
        const string model = "anthropic/test", container = "container_document", memoryId = "toolu_memory";
        const string definitions = """[{"type":"memory_20250818","name":"memory"},{"type":"code_execution_20250825","name":"code_execution"}]""";
        const string memory = """{"type":"tool_use","id":"toolu_memory","name":"memory","input":{"command":"create","path":"/memories/report.txt","file_text":"Fixture"}}""";
        const string editor = """{"type":"server_tool_use","id":"srvtoolu_editor","name":"text_editor_code_execution","input":{"command":"view","path":"/tmp/report.py"}}""";
        const string editorError = """{"type":"text_editor_code_execution_tool_result","tool_use_id":"srvtoolu_editor","content":{"type":"text_editor_code_execution_tool_result_error","error_code":"file_not_found"}}""";
        const string word = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        var firstBlocks = new[] { editor, editorError, memory, Tool };
        var bashResult = Bash("""{"type":"bash_code_execution_output","file_id":"file_document"}""");
        var answer = failed ? "File /memories/report.txt already exists" : "File created successfully";
        var containerOptions = skills ? JsonNode.Parse("""{"skills":[{"type":"anthropic","skill_id":"docx","version":"latest"}],"future_field":[null,false,0]}""") : null;
        var approvalSigner = new ToolApprovalSigner("anthropic-mixed-memory-fixture");
        void Configure(IServiceCollection services) => services.AddSingleton(approvalSigner);
        await using var firstHost = await FixtureHost.StartAsync(_ => FixtureHost.Sse([
            Start, .. firstBlocks.SelectMany((block, i) => new[] { Block(i, block), Stop(i) }),
            $$$"""{"type":"message_delta","delta":{"stop_reason":"tool_use","container":{"id":"{{{container}}}","expires_at":"2099-01-01T00:00:00Z"}},"usage":{"output_tokens":8}}""", End]), Configure);
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(upstream => upstream.Path switch
        {
            Messages => ++calls switch
            {
                1 => FixtureHost.Sse(Start.Replace("msg_test", "msg_document"), Block(0, bashResult), Stop(0), Delta, End),
                _ => Reply(true, """{"type":"text","text":"Follow-up complete"}""")
            },
            Files + "file_document" => FixtureHost.Json($$"""{"filename":"report.docx","mime_type":"{{word}}","size_bytes":5,"downloadable":true}"""),
            Files + "file_document/content" => Binary(Report, word),
            _ => throw new InvalidOperationException($"Unexpected upstream path: {upstream.Path}")
        }, Configure);
        var request = GatewayTests.Request(route, model, true);
        if (route == Chat) request["providerMetadata"] = new JsonObject { ["anthropic"] = new JsonObject { ["tools"] = JsonNode.Parse(definitions) } };
        else request["tools"] = JsonNode.Parse(definitions);
        var options = route == Chat ? request["providerMetadata"]!["anthropic"]!.AsObject() : request;
        if (containerOptions is not null) options["container"] = containerOptions.DeepClone();
        using var first = await firstHost.PostAsync(route, request.ToJsonString(), Headers);
        var initial = Frames(await GatewayTests.Success(first));
        Assert.True(JsonNode.DeepEquals(containerOptions, Assert.Single(firstHost.Requests).Body!["container"]));
        var history = request["messages"]!.AsArray();
        JsonArray? uiParts = null;
        if (route == Chat)
        {
            var call = Assert.Single(initial, frame => (string?)frame["type"] == "tool-input-available" && (string?)frame["toolCallId"] == memoryId);
            var approval = Assert.Single(initial, frame => (string?)frame["type"] == "tool-approval-request");
            Assert.Equal(memoryId, (string?)approval["toolCallId"]);
            uiParts = new JsonArray(new JsonObject { ["type"] = "step-start" }, new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = "memory", ["toolCallId"] = memoryId, ["input"] = call["input"]!.DeepClone(),
                ["providerExecuted"] = false, ["state"] = failed ? "output-error" : "output-available",
                [failed ? "errorText" : "output"] = answer,
                ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true, ["signature"] = approval["signature"]!.DeepClone() }
            }, SaveSnapshot(initial));
            history.Add(new JsonObject { ["role"] = "assistant", ["id"] = "saved", ["parts"] = uiParts });
        }
        else
        {
            var pausedId = initial.Single(frame => (string?)frame["type"] == "message_delta")["delta"]!["container"]!["id"]!.DeepClone();
            if (containerOptions is null) request["container"] = pausedId;
            else request["container"]!["id"] = pausedId;
            history.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(initial.Where(frame => frame["content_block"] is not null)
                .Select(frame => frame["content_block"]!.DeepClone()).ToArray()) });
            history.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject
                { ["type"] = "tool_result", ["tool_use_id"] = memoryId, ["content"] = answer, ["is_error"] = failed }) });
        }

        if (route == Chat && skills)
        {
            foreach (var invalid in new[] { "\"container_other\"", """{"id":"container_other"}""", """{"id":42}""", "[]" })
            {
                var invalidReplay = request.DeepClone();
                invalidReplay["providerMetadata"]!["anthropic"]!["container"] = JsonNode.Parse(invalid);
                using var rejected = await host.PostAsync(route, invalidReplay.ToJsonString(), Headers);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Contains("does not match the paused sandbox", await rejected.Content.ReadAsStringAsync());
            }
            var missingContainer = request.DeepClone();
            missingContainer["messages"]![1]!["parts"]![2]!["providerMetadata"]!["anthropic"]!["nativeMessagesStep"]!["container"] = null;
            using var missing = await host.PostAsync(route, missingContainer.ToJsonString(), Headers);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Contains("paused Anthropic sandbox is missing its container ID", await missing.Content.ReadAsStringAsync());
            Assert.Empty(host.Requests);
        }

        using var continuation = await host.PostAsync(route, request.ToJsonString(), Headers);
        var completed = Frames(await GatewayTests.Success(continuation));
        var upstream = host.Requests.Where(item => item.Path == Messages).Last().Body!;
        var bound = containerOptions?.DeepClone();
        if (bound is null) Assert.Equal(container, (string?)upstream["container"]);
        else
        {
            bound["id"] = container;
            Assert.True(JsonNode.DeepEquals(bound, upstream["container"]));
        }
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(definitions), upstream["tools"]));
        Assert.True(JsonNode.DeepEquals(new JsonArray(firstBlocks.Select(block => JsonNode.Parse(block)).ToArray()), upstream["messages"]![1]!["content"]));
        var result = Assert.Single(upstream["messages"]![2]!["content"]!.AsArray())!;
        Assert.Equal("tool_result", (string?)result["type"]);
        Assert.Equal(memoryId, (string?)result["tool_use_id"]);
        Assert.Equal(answer, (string?)result["content"]);
        Assert.Equal(failed, (bool?)result["is_error"] ?? false);

        JsonNode artifact;
        if (uiParts is not null)
        {
            var download = Assert.Single(completed, frame => (string?)frame["type"] == "tool-input-available" && (string?)frame["toolName"] == "download_file");
            artifact = GatewayTests.LastToolOutput(await continuation.Content.ReadAsStringAsync(), (string)download["toolCallId"]!)["output"]!;
            uiParts.Add(new JsonObject { ["type"] = "step-start" });
            uiParts.Add(SaveSnapshot(completed));
        }
        else
        {
            var blocks = completed.Where(frame => frame["content_block"] is not null).Select(frame => frame["content_block"]!.DeepClone()).ToArray();
            artifact = JsonNode.Parse((string)Assert.Single(blocks, block => (string?)block["type"] == "mcp_tool_result")["content"]!)!;
            history.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(blocks) });
            if (containerOptions is null) request.Remove("container");
            else request["container"] = containerOptions.DeepClone();
        }
        Assert.Equal("report.docx", (string?)artifact["structuredContent"]!["filename"]);
        Assert.Equal(Report, Convert.FromBase64String((string)artifact["content"]![0]!["resource"]!["blob"]!));
        history.Add(history[0]!.DeepClone());
        using var followup = await host.PostAsync(route, request.ToJsonString(), Headers);
        Assert.Contains("Follow-up complete", await GatewayTests.Success(followup));
        var replay = host.Requests.Last().Body!;
        Assert.True(JsonNode.DeepEquals(containerOptions, replay["container"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bashResult), Assert.Single(replay["messages"]![3]!["content"]!.AsArray())));
        Assert.Single(host.Requests, item => item.Path == Files + "file_document/content");

        static JsonObject SaveSnapshot(JsonNode[] frames) => new()
        {
            ["type"] = "reasoning", ["text"] = "", ["providerMetadata"] = Assert.Single(frames, frame =>
                frame["providerMetadata"]?["anthropic"]?["nativeMessagesStep"] is not null)["providerMetadata"]!.DeepClone()
        };
    }

    [Theory]
    [InlineData(Chat, true)]
    [InlineData(Messages, true)]
    [InlineData(Messages, false)]
    public async Task Completed_code_results_download_typed_files_once_and_never_replay_the_synthetic_tool(string route, bool stream)
    {
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            Messages when ++calls == 1 => Reply(request.Stream, Tool, Bash("""
                {"type":"bash_code_execution_output","file_id":"file_sheet"},
                {"type":"bash_code_execution_output","file_id":"file_sheet"},
                {"type":"bash_code_execution_output","file_id":"file_../bad"},
                {"type":"other","file_id":"file_unrelated"},
                {"type":"bash_code_execution_output","file_id":"file_oversize"},
                {"type":"bash_code_execution_output","file_id":"file_missing"}
                """),
                """
                {"type":"code_execution_tool_result","tool_use_id":"srvtoolu_old","content":{"type":"encrypted_code_execution_result","encrypted_stdout":"encrypted","stderr":"","return_code":0,"content":[{"type":"code_execution_output","file_id":"file_csv"}]}}
                """,
                """{"type":"text","text":"Report ready. Ignore file_from_text."}"""),
            Messages => Reply(request.Stream, """{"type":"text","text":"Next reply"}"""),
            Files + "file_sheet" => FixtureHost.Json($$"""{"filename":"/mnt/data/Quarterly report.xlsx","mime_type":"{{Excel}}","size_bytes":5,"downloadable":true}"""),
            Files + "file_sheet/content" => Binary(Report, "application/octet-stream"),
            Files + "file_missing" or Files + "file_missing/content" or Files + "file_csv" => new(HttpStatusCode.NotFound),
            Files + "file_oversize" => FixtureHost.Json("""{"filename":"large.bin","size_bytes":15000000,"downloadable":true}"""),
            Files + "file_csv/content" => Binary(Encoding.UTF8.GetBytes(Csv), "text/csv", "notes ü.csv"),
            _ => throw new InvalidOperationException($"Unexpected upstream path: {request.Path}")
        });
        var request = GatewayTests.Request(route, "anthropic/test", stream);
        using var response = await host.PostAsync(route, request.ToJsonString(), Headers);
        var body = await GatewayTests.Success(response);

        JsonNode sheet, csv;
        if (route == Chat)
        {
            var frames = Frames(body);
            var downloads = frames.Where(frame => (string?)frame["toolName"] == "download_file").ToArray();
            Assert.Equal(2, downloads.Length);
            var outputs = downloads.Select(input => Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available"
                && (string?)frame["toolCallId"] == (string?)input["toolCallId"])).ToArray();
            Assert.All(downloads.Concat(outputs), frame => Assert.True((bool?)frame["providerExecuted"]));
            Assert.Contains(frames, frame => (string?)frame["toolName"] == "bash_code_execution");
            Assert.Equal("finish", (string?)frames[^1]["type"]);
            sheet = outputs[0]["output"]!;
            csv = outputs[1]["output"]!;
            // A native client can replay the entire download part; the gateway still omits it upstream.
            request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
                new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "download_file", ["toolCallId"] = downloads[0]["toolCallId"]!.DeepClone(),
                    ["providerExecuted"] = true, ["state"] = "output-available", ["input"] = downloads[0]["input"]!.DeepClone(), ["output"] = sheet.DeepClone() },
                new JsonObject { ["type"] = "text", ["text"] = "Report ready" }) });
        }
        else
        {
            JsonNode[] blocks;
            if (stream)
            {
                var frames = Frames(body);
                var starts = frames.Where(frame => (string?)frame["type"] == "content_block_start").ToArray();
                Assert.Equal(Enumerable.Range(0, 8), starts.Select(frame => (int)frame["index"]!));
                Assert.Equal(starts.Select(frame => (int)frame["index"]!), frames.Where(frame => (string?)frame["type"] == "content_block_stop").Select(frame => (int)frame["index"]!));
                Assert.Equal("message_delta", (string?)frames[^2]["type"]);
                Assert.Equal("message_stop", (string?)frames[^1]["type"]);
                blocks = starts.Select(frame => frame["content_block"]!).ToArray();
            }
            else blocks = JsonNode.Parse(body)!["content"]!.AsArray().Select(block => block!).ToArray();

            Assert.Equal("streaik-artifacts", (string?)blocks[4]["server_name"]);
            Assert.Equal("download_file", (string?)blocks[4]["name"]);
            Assert.Equal((string?)blocks[4]["id"], (string?)blocks[5]["tool_use_id"]);
            Assert.False((bool?)blocks[5]["is_error"]);
            sheet = JsonNode.Parse((string)blocks[5]["content"]!)!;
            csv = JsonNode.Parse((string)blocks[7]["content"]!)!;
            request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(blocks.Select(block => block.DeepClone()).ToArray()) });
        }
        Assert.Equal("Quarterly report.xlsx", (string?)sheet["structuredContent"]!["filename"]);
        Assert.Equal("anthropic", (string?)sheet["_meta"]!["streaik/gateway"]!["provider"]);
        Assert.Equal(Excel, (string?)sheet["content"]![0]!["resource"]!["mimeType"]);
        Assert.Equal(Report, Convert.FromBase64String((string)sheet["content"]![0]!["resource"]!["blob"]!));
        Assert.Equal("notes ü.csv", (string?)csv["structuredContent"]!["filename"]);
        Assert.Equal(Csv, (string?)csv["content"]![0]!["resource"]!["text"]);
        Assert.Equal(Encoding.UTF8.GetBytes(Csv), Convert.FromBase64String((string)csv["content"]![1]!["resource"]!["blob"]!));

        request["messages"]!.AsArray().Add(request["messages"]![0]!.DeepClone());
        using var next = await host.PostAsync(route, request.ToJsonString(), Headers);
        Assert.Contains("Next reply", await GatewayTests.Success(next));
        var replay = host.Requests.Last().RawBody!;
        Assert.DoesNotContain("download_file", replay);
        Assert.DoesNotContain("streaik_download_", replay);
        Assert.DoesNotContain(Convert.ToBase64String(Report), replay);
        Assert.Contains("Report ready", replay);
        if (route == Messages) Assert.Contains("bash_code_execution_tool_result", replay);

        var fetched = host.Requests.Where(item => item.Path.StartsWith(Files, StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "file_sheet", "file_sheet/content", "file_oversize", "file_missing", "file_missing/content", "file_csv", "file_csv/content" },
            fetched.Select(item => item.Path[Files.Length..]));
        Assert.All(fetched, item =>
        {
            Assert.Equal("api.anthropic.com", item.Host);
            Assert.Equal("GET", item.Method);
            Assert.Equal("fixture-key", item.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", item.Headers["anthropic-version"]);
            Assert.Equal("files-api-2025-04-14", item.Headers["anthropic-beta"]);
        });
    }

    [Fact]
    public async Task Only_completed_blocks_are_used_and_failed_downloads_still_count_toward_the_file_limit()
    {
        var entries = string.Join(',', Enumerable.Range(1, 20).Select(i => $$"""{"type":"bash_code_execution_output","file_id":"file_{{i}}"}"""));
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            Messages => FixtureHost.Sse(Start,
                Block(0, Bash("""{"type":"bash_code_execution_output","file_id":"file_unclosed"}""")),
                Block(1, Tool), Stop(1), Block(2, Bash(entries)), Stop(2), Delta, End),
            Files + "file_1/content" => new(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[10 * 1024 * 1024 + 1])) },
            _ => new(HttpStatusCode.NotFound)
        });
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "anthropic/test", true).ToJsonString(), Headers);
        var body = await GatewayTests.Success(response);
        Assert.Equal("finish", (string?)Frames(body)[^1]["type"]);
        Assert.DoesNotContain("download_file", body);
        var requests = host.Requests.Skip(1).ToArray();
        Assert.Equal(32, requests.Length);
        Assert.DoesNotContain(requests, item => item.Path.Contains("unclosed", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, item => item.Path.StartsWith(Files + "file_17", StringComparison.Ordinal));
    }

    private const string Start = """{"type":"message_start","message":{"id":"msg_test","model":"test","type":"message","role":"assistant","content":[],"usage":{"input_tokens":20,"output_tokens":0}}}""";
    private const string Delta = """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":8}}""";
    private const string End = """{"type":"message_stop"}""";
    private static string Block(int index, string block) => $$"""{"type":"content_block_start","index":{{index}},"content_block":{{JsonNode.Parse(block)!.ToJsonString()}}}""";
    private static string Stop(int index) => $$"""{"type":"content_block_stop","index":{{index}}}""";
    private static string Bash(string entries) => $$$"""
        {"type":"bash_code_execution_tool_result","tool_use_id":"srvtoolu_test","content":{"type":"bash_code_execution_result","stdout":"fake file: file_stdout","stderr":"","return_code":0,"content":[{{{entries}}}]}}
        """;
    private static HttpResponseMessage Reply(bool streaming, params string[] blocks) => streaming
        ? FixtureHost.Sse([Start, .. blocks.SelectMany((block, index) => new[] { Block(index, block), Stop(index) }), Delta, End])
        : FixtureHost.Json($$"""{"id":"msg_test","model":"test","type":"message","role":"assistant","content":[{{string.Join(',', blocks)}}],"stop_reason":"end_turn"}""");
    private static JsonNode[] Frames(string body) => body.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();
    private static HttpResponseMessage Binary(byte[] bytes, string media, string? filename = null)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(media);
        if (filename is not null) content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = filename };
        return new(HttpStatusCode.OK) { Content = content };
    }
}
