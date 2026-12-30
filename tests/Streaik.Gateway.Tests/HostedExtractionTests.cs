using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class HostedExtractionTests
{
    private const string Result = """
        {"id":"r","object":"response","created_at":1700000000,"status":"completed","model":"gpt-5",
         "output":[{"id":"msg","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"{\"Name\":\"Alice\"}","annotations":[]}]}],
         "usage":{"input_tokens":4,"output_tokens":2,"total_tokens":6}}
        """;

    private static JsonObject Turn(string path)
    {
        var options = new JsonObject { ["model"] = "openai/gpt-5", ["referenceDate"] = "2024-02-29", ["reasoning"] = "high",
            ["maxOutputTokens"] = 321, ["fields"] = new JsonObject { ["Name"] = new JsonObject { ["type"] = "text" } } };
        var schema = new JsonObject { ["type"] = "object", ["extraction"] = options.DeepClone() };
        const string data = "data:image/png;base64,AQID";
        const string file = "invoice.png";
        object attachment = path switch
        {
            "/api/chat" => new { type = "file", filename = file, mediaType = "image/png", url = data },
            "/v1/responses" => new { type = "input_file", filename = file, file_data = data },
            "/v1/messages" => new { type = "document", title = file, source = new { type = "base64", media_type = "image/png", data = "AQID" } },
            _ => new { type = "file", file = new { filename = file, file_data = data } }
        };
        options["type"] = "extraction";
        options["name"] = "extraction";
        object descriptor = path switch
        {
            "/api/chat" => new { name = "extraction", inputSchema = schema },
            "/v1/responses" => options,
            "/v1/messages" => new { name = "extraction", input_schema = schema },
            _ => new { type = "function", function = new { name = "extraction", parameters = schema } }
        };
        var body = new JsonObject { ["model"] = path == "/v1/messages" ? "anthropic/test" : "openai/test",
            ["tools"] = new JsonArray(JsonSerializer.SerializeToNode(descriptor)) };
        if (path == "/v1/messages") body["max_tokens"] = 400;
        var parts = path == "/api/chat" ? "parts" : "content";
        var history = new JsonArray();
        foreach (var id in new[] { "old", "new" })
        {
            var message = new JsonObject { ["role"] = "user", [parts] = new JsonArray(JsonSerializer.SerializeToNode(attachment)) };
            if (path == "/api/chat") message["id"] = id;
            history.Add(message);
        }
        body[path == "/v1/responses" ? "input" : "messages"] = history;
        return body;
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/chat/completions")]
    public async Task Replaces_user_history_once_and_consumes_descriptor(string path)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Body?["model"]?.ToString() == "gpt-5"
            ? FixtureHost.Json(Result) : FixtureHost.Reply(request), services => services.AddStreaikHostedTools());
        using var response = await host.PostAsync(path, Turn(path).ToJsonString(), ("X-OpenAI-Key", "extract-key"),
            ("X-Anthropic-Key", "answer-key"), ("anthropic-version", "2023-06-01"));
        await GatewayTests.Success(response);
        var calls = host.Requests.Where(r => r.Body is not null).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("Bearer extract-key", calls[0].Headers["Authorization"]);
        Assert.Contains("AQID", calls[0].Body!.ToJsonString());
        Assert.Contains("2024-02-29", calls[0].Body!.ToJsonString());
        var inference = calls[1].Body!.ToJsonString();
        Assert.DoesNotContain("AQID", inference);
        Assert.DoesNotContain("extraction", inference);
        Assert.Contains("invoice.png", inference);
        Assert.Equal(3, inference.Split("Alice").Length);
    }

    private static JsonObject ReadTurn(string path, bool combined)
    {
        var turn = JsonNode.Parse(Turn(path).ToJsonString().Replace("image/png", "text/plain").Replace("invoice.png", "invoice.txt")
            .Replace("AQID", "cHJpdmF0ZQ=="))!.AsObject();
        var tools = turn["tools"]!.AsArray();
        var read = JsonNode.Parse(tools[0]!.ToJsonString().Replace("extraction", "file_read"))!;
        var settings = path switch
        {
            "/api/chat" => read["inputSchema"]!["file_read"]!,
            "/v1/responses" => read,
            "/v1/messages" => read["input_schema"]!["file_read"]!,
            _ => read["function"]!["parameters"]!["file_read"]!
        };
        foreach (var key in new[] { "model", "referenceDate", "reasoning", "maxOutputTokens", "fields" }) settings.AsObject().Remove(key);
        settings["execution"] = "client";
        if (!combined) tools.Clear();
        tools.Add(read);
        return turn;
    }

    [Theory]
    [InlineData("/api/chat", false)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/chat/completions", true)]
    public async Task File_read_is_consumed_before_extraction_regardless_of_descriptor_order_or_execution(string path, bool combined)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Body?["model"]?.ToString() == "gpt-5"
            ? FixtureHost.Json(Result) : FixtureHost.Reply(request), services => services.AddStreaikHostedTools());
        using var response = await host.PostAsync(path, ReadTurn(path, combined).ToJsonString(), ("X-OpenAI-Key", "test"),
            ("X-Anthropic-Key", "test"), ("anthropic-version", "2023-06-01"));
        await GatewayTests.Success(response);
        var calls = host.Requests.Where(r => r.Body is not null).Select(r => r.Body!.ToJsonString()).ToArray();
        Assert.Equal(combined ? 2 : 1, calls.Length);
        Assert.Contains("private", calls[0]);
        Assert.All(calls, body => { Assert.DoesNotContain("cHJpdmF0ZQ", body); Assert.DoesNotContain("file_read", body); });
        Assert.Equal(3, calls[^1].Split("invoice.txt").Length);
        if (combined) { Assert.DoesNotContain("private", calls[^1]); Assert.Contains("Alice", calls[^1]); }
    }

    [Fact]
    public async Task Standalone_preserves_links_and_unsupported_files_but_combined_requires_complete_text()
    {
        const string path = "/v1/responses";
        const string url = "https://example.test/remote.pdf";
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply, services => services.AddStreaikHostedTools());
        foreach (var combined in new[] { false, true })
        {
            var turn = ReadTurn(path, combined);
            var parts = turn["input"]![0]!["content"]!.AsArray();
            parts[0] = new JsonObject { ["type"] = "input_file", ["file_url"] = url, ["filename"] = "remote.pdf" };
            parts.Add(new JsonObject { ["type"] = "input_file", ["filename"] = "image.png", ["file_data"] = "data:image/png;base64,AQID" });
            using var response = await host.PostAsync(path, turn.ToJsonString(), ("X-OpenAI-Key", "test"));
            if (combined) Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, response.StatusCode);
            else await GatewayTests.Success(response);
        }
        var wire = Assert.Single(host.Requests, r => r.Body is not null).Body!.ToJsonString();
        Assert.Contains(url, wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("file_read", wire);
    }

    [Fact]
    public async Task File_read_rejects_duplicate_and_unreadable_input_without_dispatch()
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply, services => services.AddStreaikHostedTools());
        const string path = "/v1/responses";
        var turn = ReadTurn(path, false);
        using var failed = await host.PostAsync(path, turn.ToJsonString().Replace("text/plain", "application/pdf"), ("X-OpenAI-Key", "test"));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        turn["tools"]!.AsArray().Add(turn["tools"]![0]!.DeepClone());
        using var duplicate = await host.PostAsync(path, turn.ToJsonString(), ("X-OpenAI-Key", "test"));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Body is not null);
    }

    [Fact]
    public async Task Invalid_output_never_falls_back_and_duplicates_are_rejected_before_dispatch()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(Result.Replace("Name", "other")),
            services => services.AddStreaikHostedTools());
        var turn = Turn("/v1/responses");
        using var failed = await host.PostAsync("/v1/responses", turn.ToJsonString(), ("X-OpenAI-Key", "test"));
        Assert.False(failed.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Body is not null);
        var tools = turn["tools"]!.AsArray();
        tools.Add(tools[0]!.DeepClone());
        using var duplicate = await host.PostAsync("/v1/responses", turn.ToJsonString(), ("X-OpenAI-Key", "test"));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Single(host.Requests, r => r.Body is not null);
    }
}
