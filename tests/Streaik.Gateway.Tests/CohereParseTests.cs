using System.Net;
using System.Text.Json.Nodes;
using Streaik.Catalog;

namespace Streaik.Gateway.Tests;

public sealed class CohereParseTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Model = "cohere/parse-v5.0";
    private const string Bytes = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR5cAAAAASUVORK5CYII=";
    private const string Png = "data:image/png;base64," + Bytes;
    private const string RemoteImage = "https://images.example.test/photo.png?a=signature%2Fvalue";
    private static readonly (string Name, string Value) Key = ("X-Cohere-Key", "cohere-key");

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Cohere_Parse_returns_native_markdown_usage_and_page_cost(string path, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(req =>
        {
            Assert.Equal("api.cohere.com", req.Host);
            Assert.Equal("/v2/parse", req.Path);
            Assert.Equal("Bearer cohere-key", req.Headers["Authorization"]);
            Assert.Equal("parse-v5.0", (string?)req.Body!["model"]);
            Assert.Equal("image_url", (string?)req.Body["document"]!["type"]);
            Assert.Equal(Png, (string?)req.Body["document"]!["image_url"]);
            Assert.Equal("markdown", (string?)req.Body["output_format"]);
            Assert.False(req.Body.AsObject().ContainsKey("detail"));
            return FixtureHost.Json("""
                {"id":"parsed","pages":[{"type":"markdown","index":0,"markdown":{"content":"# Report"},"future":{"bounding_box":[1,2]}}],
                 "meta":{"tokens":{"input_tokens":4.0,"output_tokens":2},"billed_units":{"pages":1,"images":1}},"finish_reason":"COMPLETE"}
                """);
        }, basetenCohereBria: true);
        using var response = await host.PostAsync(path, Request(path, stream).ToJsonString(), Key);
        var body = await GatewayTests.Success(response);
        Assert.Single(host.Requests);
        var frames = stream ? Frames(body).ToArray() : [JsonNode.Parse(body)!];
        JsonNode? usage, metadata, cohere;
        switch (path)
        {
            case Chat:
                var text = stream ? frames[0]["choices"]![0]!["delta"]!["content"] : frames[0]["choices"]![0]!["message"]!["content"];
                Assert.Equal("# Report", (string?)text);
                if (stream)
                {
                    Assert.Equal("stop", (string?)frames[^2]["choices"]![0]!["finish_reason"]);
                    Assert.Empty(frames[^1]["choices"]!.AsArray());
                    Assert.Contains("data: [DONE]", body);
                }
                usage = frames[^1]["usage"];
                Assert.Equal(6, (int?)usage!["total_tokens"]);
                metadata = frames[stream ? ^2 : ^1]["metadata"];
                cohere = frames[stream ? ^2 : ^1]["providerMetadata"]!["cohere"];
                break;
            case Responses:
                var result = stream ? frames.Single(frame => (string?)frame["type"] == "response.completed")["response"]! : frames[0];
                Assert.Equal("# Report", (string?)result["output"]![0]!["content"]![0]!["text"]);
                if (stream) Assert.Contains(frames, frame => (string?)frame["type"] == "response.output_text.delta" && (string?)frame["delta"] == "# Report");
                usage = result["usage"];
                Assert.Equal(6, (int?)usage!["total_tokens"]);
                metadata = result["metadata"];
                cohere = metadata!["cohere"];
                break;
            case Messages:
                Assert.Equal("# Report", (string?)(stream
                    ? frames.Single(frame => (string?)frame["type"] == "content_block_delta")["delta"]!["text"] : frames[0]["content"]![0]!["text"]));
                usage = stream ? frames.Single(frame => (string?)frame["type"] == "message_delta")["usage"] : frames[0]["usage"];
                metadata = frames[^1]["metadata"];
                cohere = metadata!["cohere"];
                break;
            default:
                Assert.Contains(frames, frame => (string?)frame["type"] == "text-delta" && (string?)frame["delta"] == "# Report");
                var finish = frames.Single(frame => (string?)frame["type"] == "finish")["messageMetadata"]!;
                usage = finish["usage"];
                metadata = finish["providerMetadata"];
                cohere = metadata!["cohere"];
                break;
        }
        var (input, output) = path switch { Chat => ("prompt_tokens", "completion_tokens"), Web => ("promptTokens", "completionTokens"), _ => ("input_tokens", "output_tokens") };
        Assert.Equal(4, (int?)usage![input]);
        Assert.Equal(2, (int?)usage[output]);
        Assert.Equal(0.0015m, (decimal?)metadata!["gateway"]!["cost"]);
        Assert.Equal(1m, (decimal?)cohere!["billed_units"]!["pages"]);
        Assert.Equal(1m, (decimal?)cohere["billed_units"]!["images"]);
        Assert.Equal(2, (int?)cohere["documents"]![0]!["pages"]![0]!["future"]!["bounding_box"]![1]);
    }

    [Fact]
    public async Task Cohere_Parse_prices_billed_pages_without_tokens_and_uses_only_the_latest_turn()
    {
        var rates = ProviderCatalog.ReadPricing("cohere")![Model]!["pricing"]!.AsObject();
        Assert.Equal("0.0015", (string?)rates["input"]);
        Assert.False(rates.ContainsKey("output"));
        await using var host = await FixtureHost.StartAsync(req => (string?)req.Body!["document"]!["image_url"] switch
        {
            Png => FixtureHost.Json("""{"pages":[{"markdown":{"content":"first"}}],"meta":{"billed_units":{"pages":1}}}"""),
            RemoteImage => FixtureHost.Json("""{"pages":[{"markdown":{"content":"second"}}],"meta":{"billed_units":{"pages":2.0}},"finish_reason":"MAX_TOKENS"}"""),
            _ => throw new InvalidOperationException("Unexpected OCR input.")
        }, basetenCohereBria: true);
        using var response = await host.PostAsync(Responses, $$"""
            {"model":"{{Model}}","input":[{"role":"user","content":[{"type":"input_image","image_url":"https://example.test/old.png"}]},
              {"role":"user","content":[{"type":"input_file","filename":"report.png","file_data":"{{Bytes}}","detail":"high"},
              {"type":"input_image","image_url":"{{RemoteImage}}"}]}]}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(2, host.Requests.Count());
        Assert.Equal("first\n\nsecond", (string?)result["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal("incomplete", (string?)result["status"]);
        Assert.Null(result["usage"]);
        Assert.Equal(3m, (decimal?)result["metadata"]!["cohere"]!["billed_units"]!["pages"]);
        Assert.Equal(0.0045m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cohere_Parse_chat_stream_preserves_page_cost_without_emitting_a_synthetic_usage_chunk(bool tokensReported)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(tokensReported
            ? """{"pages":[{"markdown":{"content":"text"}}],"meta":{"billed_units":{"pages":1},"tokens":{"input_tokens":5,"output_tokens":1}}}"""
            : """{"pages":[{"markdown":{"content":"text"}}],"meta":{"billed_units":{"pages":1}}}"""), basetenCohereBria: true);
        var request = Request(Chat, true);
        if (tokensReported) request.Remove("stream_options");
        using var response = await host.PostAsync(Chat, request.ToJsonString(), Key);
        var frames = Frames(await GatewayTests.Success(response)).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.All(frames, frame => Assert.Null(frame["usage"]));
        Assert.Equal(0.0015m, (decimal?)frames[^1]["metadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Cohere_Parse_app_chat_reports_page_cost_when_tokens_are_absent()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"pages":[{"markdown":{"content":"# Report"}}],"meta":{"billed_units":{"pages":1}}}
            """), basetenCohereBria: true);
        using var response = await host.PostAsync(Web, Request(Web, true).ToJsonString(), Key);
        var finish = Frames(await GatewayTests.Success(response)).Single(frame => (string?)frame["type"] == "finish")["messageMetadata"]!;
        Assert.Null(finish["usage"]?["totalTokens"]);
        Assert.Equal(1m, (decimal?)finish["providerMetadata"]!["cohere"]!["billed_units"]!["pages"]);
        Assert.Equal(0.0015m, (decimal?)finish["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Cohere_Parse_rejects_PDFs_without_calling_the_image_endpoint()
    {
        await using var host = await FixtureHost.StartAsync(basetenCohereBria: true);
        using var response = await host.PostAsync(Responses, $$"""
            {"model":"{{Model}}","input":[{"role":"user","content":[{"type":"input_file","filename":"report.pdf","file_data":"data:application/pdf;base64,JVBERg=="}]}]}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("not PDFs", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    private static JsonObject Request(string path, bool stream)
    {
        var request = JsonNode.Parse(path switch
        {
            Chat => $$$"""{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"{{{Png}}}"}}]}],"stream_options":{"include_usage":true}}""",
            Responses => $$"""{"input":[{"role":"user","content":[{"type":"input_image","image_url":"{{Png}}","detail":"high"}]}]}""",
            Messages => $$$"""{"max_tokens":64,"messages":[{"role":"user","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{Bytes}}}"}}]}]}""",
            _ => $$"""{"messages":[{"role":"user","id":"u","parts":[{"type":"file","mediaType":"image/png","filename":"report.png","url":"{{Png}}"}]}]}"""
        })!.AsObject();
        request["model"] = Model;
        if (path != Web) request["stream"] = stream;
        if (path == Chat && !stream) request.Remove("stream_options");
        return request;
    }

    private static IEnumerable<JsonNode> Frames(string stream) => stream.Split('\n')
        .Select(line => line.TrimEnd('\r')).Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])!);
}
