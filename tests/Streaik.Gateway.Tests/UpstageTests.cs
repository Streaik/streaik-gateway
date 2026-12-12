using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class UpstageTests
{
    private static readonly (string, string) Key = ("x-upstage-key", "upstage-fixture");
    private const string Markdown = "# Heading\n\n| A | B |\n| - | - |\n| 1 | 2 |\n";
    private const string Parsed = """
        {"model":"document-parse-260930","api":"2.0","content":{"markdown":"# Heading\n\n| A | B |\n| - | - |\n| 1 | 2 |\n","text":"not Markdown"},"usage":{"pages":2,"standard":[1,2]}}
        """;

    [Theory]
    [InlineData("/api/chat", true, false)]
    [InlineData("/v1/chat/completions", false, false)]
    [InlineData("/v1/chat/completions", true, true)]
    [InlineData("/v1/responses", false, true)]
    [InlineData("/v1/responses", true, false)]
    public async Task Document_parse_uploads_inline_files_and_returns_native_markdown(string route, bool stream, bool image)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(Parsed), tetrateUpstageTypecast: true);
        var attachment = JsonNode.Parse((route, image) switch
        {
            ("/api/chat", _) => """{"type":"file","mediaType":"application/pdf","filename":"scan.pdf","url":"data:application/pdf;base64,JVBERg=="}""",
            ("/v1/responses", true) => """{"type":"input_image","image_url":"data:image/png;base64,UE5H"}""",
            ("/v1/responses", false) => """{"type":"input_file","filename":"scan.pdf","file_data":"data:application/pdf;base64,JVBERg=="}""",
            (_, true) => """{"type":"image_url","image_url":{"url":"data:image/png;base64,UE5H"}}""",
            _ => """{"type":"file","file":{"filename":"scan.pdf","file_data":"data:application/pdf;base64,JVBERg=="}}"""
        });
        var message = new JsonObject { ["role"] = "user", [route == "/api/chat" ? "parts" : "content"] = new JsonArray(attachment) };
        if (route == "/api/chat") message["id"] = "u";
        var payload = new JsonObject { ["model"] = "upstage/document-parse", [route == "/v1/responses" ? "input" : "messages"] = new JsonArray(message) };
        if (route != "/api/chat") payload["stream"] = stream;

        using var response = await host.PostAsync(route, payload.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        if (stream)
        {
            var events = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line[6..])).ToArray();
            var text = route switch
            {
                "/api/chat" => events.Single(evt => (string?)evt!["type"] == "text-delta")!["delta"],
                "/v1/responses" => events.Single(evt => (string?)evt!["type"] == "response.output_text.delta")!["delta"],
                _ => events.Single(evt => evt!["choices"] is JsonArray { Count: > 0 })!["choices"]![0]!["delta"]!["content"]
            };
            Assert.Equal(Markdown, (string?)text);
            Assert.Contains("\"pages\":2", wire);
        }
        else
        {
            var body = JsonNode.Parse(wire)!;
            var text = route == "/v1/responses" ? body["output"]![0]!["content"]![0]!["text"] : body["choices"]![0]!["message"]!["content"];
            Assert.Equal(Markdown, (string?)text);
            Assert.Equal(2, (int?)body["providerMetadata"]!["upstage"]!["documents"]![0]!["usage"]!["pages"]);
            Assert.Null(body["usage"]);
        }
        Assert.DoesNotContain("\"cost\"", wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1/document-digitization", request.Path);
        Assert.Equal("Bearer upstage-fixture", request.Headers["Authorization"]);
        Assert.Contains("name=document;", request.RawBody);
        Assert.Contains(image ? "image/png" : "application/pdf", request.RawBody);
        Assert.Contains(image ? "PNG" : "%PDF", request.RawBody);
        Assert.Contains("name=model\r\n\r\ndocument-parse", request.RawBody);
        Assert.Contains("name=ocr\r\n\r\nforce", request.RawBody);
        Assert.Contains("name=output_formats\r\n\r\n[\"markdown\"]", request.RawBody);
    }

    [Fact]
    public async Task Document_parse_uploads_only_the_latest_user_turn_in_attachment_order()
    {
        await using var host = await FixtureHost.StartAsync(request => request.RawBody!.Contains("first.pdf", StringComparison.Ordinal)
            ? FixtureHost.Json(Parsed)
            : FixtureHost.Json("""{"content":{"markdown":"## Second"},"usage":{"pages":1}}"""), tetrateUpstageTypecast: true);
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"upstage/document-parse","messages":[
              {"role":"user","content":[{"type":"file","file":{"filename":"old.pdf","file_data":"JVBERg=="}}]},
              {"role":"assistant","content":"Old document"},
              {"role":"user","content":[{"type":"file","file":{"filename":"first.pdf","file_data":"data:application/pdf;base64,JVBERg=="}},
                {"type":"image_url","image_url":{"url":"data:image/png;base64,UE5H"}}]}]}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(Markdown + "\n\n## Second", (string?)result["choices"]![0]!["message"]!["content"]);
        var documents = result["providerMetadata"]!["upstage"]!["documents"]!.AsArray();
        Assert.Equal(new[] { 2, 1 }, documents.Select(document => (int)document!["usage"]!["pages"]!));
        Assert.Collection(host.Requests,
            first => Assert.Contains("first.pdf", first.RawBody),
            second => Assert.Contains("image/png", second.RawBody));
    }

    [Fact]
    public async Task Document_parse_rejects_remote_files_before_any_upload()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(Parsed), tetrateUpstageTypecast: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"upstage/document-parse","input":[{"role":"user","content":[
              {"type":"input_file","file_data":"data:application/pdf;base64,JVBERg=="},
              {"type":"input_file","file_url":"https://example.com/remote.pdf"}]}]}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_passes_through_stateless_history_and_prices_native_usage(bool stream)
    {
        const string result = """
            {"id":"resp_1","object":"response","created_at":1,"model":"solar-pro-4-260806","status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"reasoning","id":"rs_1","summary":[],"content":[{"type":"reasoning_text","text":"thinking"}]}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":4},"output_tokens":2,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":12}}
            """;
        await using var host = await FixtureHost.StartAsync(request => request.Stream
            ? new(HttpStatusCode.OK) { Content = new StringContent("""
                event: response.reasoning_text.delta
                data: {"type":"response.reasoning_text.delta","sequence_number":0,"item_id":"rs_1","output_index":0,"content_index":0,"delta":"thinking"}

                event: response.incomplete
                """ + $"\ndata: {{\"type\":\"response.incomplete\",\"sequence_number\":1,\"response\":{result}}}\n\n", Encoding.UTF8, "text/event-stream") }
            : FixtureHost.Json(result), tetrateUpstageTypecast: true);
        using var response = await host.PostAsync("/v1/responses", $$"""
            {"model":"upstage/solar-pro-4","stream":{{(stream ? "true" : "false")}},"frequency_penalty":0.8,
              "input":[{"role":"user","content":"first"},{"type":"function_call","call_id":"call_1","name":"lookup","arguments":"{}"},{"type":"function_call_output","call_id":"call_1","output":"found"},{"role":"user","content":"next"}]}
            """, Key);
        var wire = await GatewayTests.Success(response);
        var root = stream ? JsonNode.Parse(wire.Split('\n').Single(line => line.StartsWith("data: {", StringComparison.Ordinal) && line.Contains("\"response.incomplete\""))[6..])!["response"]! : JsonNode.Parse(wire)!;
        Assert.Equal("incomplete", (string?)root["status"]);
        Assert.Equal("thinking", (string?)root["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal(0.00000444m, (decimal?)root["metadata"]!["gateway"]!["cost"]);
        if (stream) Assert.Contains("event: response.reasoning_text.delta", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/responses", sent.Path);
        Assert.Equal(0.8m, (decimal?)sent.Body!["frequency_penalty"]);
        Assert.Equal("function_call_output", (string?)sent.Body["input"]![2]!["type"]);
        Assert.Equal("found", (string?)sent.Body["input"]![2]!["output"]);
        Assert.False((bool?)sent.Body["store"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Embed_2_uses_the_catalog_token_rate_only_when_usage_is_reported(bool hasUsage)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""
            {"object":"list","model":"solar-embedding-2-query","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{{(hasUsage ? """{"prompt_tokens":12,"total_tokens":12}""" : "null")}}}
            """), tetrateUpstageTypecast: true);
        using var response = await host.PostAsync("/api/embeddings", """{"model":"upstage/solar-embedding-2-query","values":["test"]}""", Key);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(hasUsage ? 0.00000024m : (decimal?)null, (decimal?)body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal("/v1/embeddings", Assert.Single(host.Requests).Path);
    }
}
