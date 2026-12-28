using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class JinaLanguageTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Reader = "jina/ReaderLM-v2", Ocr = "jina/jina-ocr-v1", Vlm = "jina/jina-vlm";
    private const string Url = "https://source.example/document.pdf?sig=private-url", Image = "https://source.example/page.png";
    private const string Schema = """{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}""";
    private static readonly (string Name, string Value) Key = ("x-jina-key", "jina-test-key");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_lists_hosted_language_models_once_and_preserves_live_metadata(bool live)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(("GET", "api.jina.ai", "/v1/models"), (call.Method, call.Host, call.Path));
            return live ? FixtureHost.Json("""
                {"data":[
                 {"id":"jina-ai/jina-ocr-v1","name":"Jina OCR","description":"OCR via Chat Completions","context_length":32000,"max_output_length":8192},
                 {"id":"jina-ai/jina-vlm","output_modalities":["text"]},
                 {"id":"jina-ai/jina-vlm-v1","output_modalities":["text"]},
                 {"id":"jina-ai/readerlm-v2","output_modalities":["text"],"context_length":524000},
                 {"id":"jina-ai/reader-lm-0.5b","output_modalities":["text"]},
                 {"id":"jina-ai/READER-LM-1.5B","output_modalities":["text"]},
                 {"id":"jina-ai/jina-colbert-v2","output_modalities":["embeddings"]}]}
                """) : FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable);
        });
        using var response = await host.GetAsync("/v1/models", Key);
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var language = catalog.Where(model => (string?)model!["type"] == "language").Select(model => (string?)model!["id"]).Order(StringComparer.Ordinal);
        Assert.Equal([Reader, "jina/jina-deepsearch-v1", Ocr, Vlm], language);
        Assert.DoesNotContain(catalog, model => ((string?)model!["id"])!.StartsWith("jina/reader-lm-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["embedding", "reranking"], catalog.Where(model => (string?)model!["id"] == "jina/jina-colbert-v2")
            .Select(model => (string?)model!["type"]).Order());
        Assert.Contains(catalog, model => (string?)model!["id"] == "jina/jina-decision-v1" && (string?)model["type"] == "decision");
        if (live)
        {
            var ocr = Assert.Single(catalog, model => (string?)model!["id"] == Ocr)!;
            Assert.Equal("OCR via Chat Completions", (string?)ocr["description"]);
            Assert.Equal(32000, (int?)ocr["context_window"]);
            Assert.Equal(524000, (int?)Assert.Single(catalog, model => (string?)model!["id"] == Reader)!["context_window"]);
        }
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    [InlineData(Vercel)]
    public async Task OCR_preserves_native_image_schema_and_stream_usage(string route)
    {
        var image = route == Vercel ? Image : "data:image/png;base64,AQID";
        await using var host = await Start(call =>
        {
            Native(call, "api.jina.ai", Chat);
            Assert.Equal("jina-ocr-v1", (string?)call.Body!["model"]);
            Assert.Equal(image, (string?)call.Body["messages"]![0]!["content"]!.AsArray()
                .Single(part => (string?)part!["type"] == "image_url")!["image_url"]!["url"]);
            Assert.Equal("json_schema", (string?)call.Body["response_format"]!["type"]);
            Assert.Equal("string", (string?)call.Body["response_format"]!["json_schema"]!["schema"]!["properties"]!["title"]!["type"]);
            Assert.Equal(600, (int?)call.Body["max_completion_tokens"]);
            Assert.Null(call.Body["max_tokens"]);
            Assert.True((bool?)call.Body["stream_options"]!["include_usage"]);
            return FixtureHost.Sse(
                """{"id":"ocr","model":"jina-ocr-v1","choices":[{"index":0,"delta":{"content":"OCR result"},"finish_reason":"stop"}]}""",
                """{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":9,"total_tokens":21,"ocr_tokens":7}}""", "[DONE]");
        });
        var request = JsonNode.Parse(route switch
        {
            Chat => $$$$"""{"stream":true,"stream_options":{"include_usage":true},"max_tokens":600,"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"{{{{image}}}}"}}]}],"response_format":{"type":"json_schema","json_schema":{"name":"scan","schema":{{{{Schema}}}} }}}""",
            Messages => $$$$"""{"stream":true,"max_tokens":600,"messages":[{"role":"user","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"AQID"}}]}],"output_config":{"format":{"type":"json_schema","schema":{{{{Schema}}}} }}}""",
            Responses => $$$$"""{"stream":true,"max_output_tokens":600,"input":[{"role":"user","content":[{"type":"input_image","image_url":"{{{{image}}}}"}]}],"text":{"format":{"type":"json_schema","name":"scan","schema":{{{{Schema}}}} }}}""",
            _ => $$$$"""{"maxOutputTokens":600,"messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"image/png","url":"{{{{image}}}}"}]}],"response_format":{"type":"json_schema","name":"scan","schema":{{{{Schema}}}} }}"""
        })!.AsObject();
        request["model"] = Ocr;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("OCR result", wire);
        Assert.Contains("ocr_tokens", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task VLM_uses_beta_host_and_passes_through_multimodal_chat_and_usage()
    {
        await using var host = await Start(call =>
        {
            Native(call, "api-beta-vlm.jina.ai", Chat);
            Assert.Equal("jina-vlm-v1", (string?)call.Body!["model"]);
            var parts = call.Body["messages"]![0]!["content"]!.AsArray();
            Assert.Equal("Describe this image", (string?)parts[0]!["text"]);
            Assert.Equal(Image, (string?)parts[1]!["image_url"]!["url"]);
            Assert.Equal(30, (int?)call.Body["max_tokens"]);
            return FixtureHost.Json("""
                {"id":"vlm","model":"jina-vlm-v1","choices":[{"index":0,"message":{"role":"assistant","content":"A page"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":25,"completion_tokens":2,"total_tokens":27,"image_tokens":20}}
                """);
        });
        using var response = await host.PostAsync(Chat, $$$"""
            {"model":"{{{Vlm}}}","max_tokens":30,"messages":[{"role":"user","content":[{"type":"text","text":"Describe this image"},
             {"type":"image_url","image_url":{"url":"{{{Image}}}"}}]}]}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("A page", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal(20, (int?)result["usage"]!["image_tokens"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    [InlineData(Vercel, true)]
    public async Task Reader_returns_assistant_markdown_and_native_usage_from_url_attachments(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            Native(call, "r.jina.ai", "/");
            Assert.Equal("application/json", call.Headers["Accept"]);
            Assert.Equal("readerlm-v2", call.Headers["X-Respond-With"]);
            Assert.Equal(Url, (string?)call.Body!["url"]);
            Assert.Null(call.Body["respondWith"]);
            Assert.Equal("all", (string?)call.Body["retainLinks"]);
            var result = FixtureHost.Json($$$"""
                {"code":200,"status":20000,"data":{"url":"{{{Url}}}","content":"# Reader result","title":"Page"},
                 "meta":{"usage":{"outputTokens":8,"measuredTokens":10,"scaledTokens":30,"tokens":30}},"authorization":"{{{Key.Value}}}"}
                """);
            result.Headers.Add("x-request-id", "reader-request-id");
            return result;
        });
        var request = Document(route);
        if (route != Vercel) request["stream"] = stream;
        var options = JsonNode.Parse("""{"jina":{"retainLinks":"all","respondWith":"text","url":"https://wrong.example/"}}""");
        request[route == Vercel ? "providerMetadata" : "providerOptions"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("# Reader result", wire);
        Assert.Contains("scaledTokens", wire);
        Assert.Contains("reader-request-id", wire);
        Assert.DoesNotContain("tool-input", wire);
        Assert.DoesNotContain("private-url", wire);
        Assert.DoesNotContain(Key.Value, wire);
        if (route == Chat && !stream)
        {
            var result = JsonNode.Parse(wire)!;
            Assert.Equal("# Reader result", (string?)result["choices"]![0]!["message"]!["content"]);
            Assert.Equal(8, (int?)result["usage"]!["completion_tokens"]);
            Assert.Equal(30, (int?)result["usage"]!["total_tokens"]);
        }
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Reader, "\"https://source.example/page\"")]
    [InlineData(Reader, "[{\"type\":\"file\",\"file\":{\"file_data\":\"data:application/pdf;base64,AQID\"}}]")]
    [InlineData(Reader, "[{\"type\":\"file\",\"file\":{\"file_data\":\"https://user:pass@source.example/page\"}}]")]
    [InlineData("jina/reader-lm-0.5b", "\"test\"")]
    [InlineData("jina/reader-lm-1.5b", "\"test\"")]
    public async Task Reader_rejects_non_url_attachments_and_unhosted_variants_without_upstream_calls(string model, string content)
    {
        await using var host = await Start(call => throw new InvalidOperationException(call.Path));
        using var response = await host.PostAsync(Chat, $$"""
            {"model":"{{model}}","messages":[{"role":"user","content":{{content}} }]}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Reader_uses_ordered_latest_user_attachments_and_does_not_repeat_submissions()
    {
        await using var host = await Start(call =>
        {
            Native(call, "r.jina.ai", "/");
            return (string?)call.Body!["url"] switch
            {
                "https://source.example/first" => FixtureHost.Json("""{"data":{"content":"first read"}}"""),
                "https://source.example/second" => FixtureHost.Json("""{"data":{"content":"second read"}}"""),
                _ => throw new InvalidOperationException("Unexpected Reader URL")
            };
        });
        using var response = await host.PostAsync(Chat, $$$"""
            {"model":"{{{Reader}}}","stream":true,"messages":[{"role":"user","content":[{"type":"file","file":{"file_data":"https://source.example/old"}}]},
             {"role":"assistant","content":"old read"},{"role":"user","content":[
              {"type":"file","file":{"file_data":"https://source.example/first"}},
              {"type":"file","file":{"file_data":"https://source.example/second"}}]}]}
            """, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("first read\\n\\nsecond read", wire);
        Assert.Equal(["https://source.example/first", "https://source.example/second"], host.Requests.Select(call => (string?)call.Body!["url"]));
    }

    [Fact]
    public async Task Reader_ignores_earlier_responses_image_attachments_and_preserves_upstream_errors()
    {
        await using var host = await Start(call =>
        {
            Native(call, "r.jina.ai", "/");
            Assert.Equal(Url, (string?)call.Body!["url"]);
            return FixtureHost.Json("""{"code":429,"name":"RateLimitTriggeredError","message":"Reader rate limit reached."}""",
                HttpStatusCode.TooManyRequests);
        });
        var request = Document(Responses);
        request["input"]!.AsArray().Insert(0, JsonNode.Parse($$"""
            {"role":"user","content":[{"type":"input_image","image_url":"{{Image}}"}]}
            """));
        using var response = await host.PostAsync(Responses, request.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains("Reader rate limit reached.", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static JsonObject Document(string route)
    {
        var request = JsonNode.Parse(route switch
        {
            Chat => $$$"""{"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{Url}}}"}}]}]}""",
            Messages => $$$"""{"max_tokens":600,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"url","url":"{{{Url}}}"}}]}]}""",
            Responses => $$"""{"input":[{"role":"user","content":[{"type":"input_file","file_url":"{{Url}}"}]}]}""",
            _ => $$"""{"messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"{{Url}}"}]}]}"""
        })!.AsObject();
        request["model"] = Reader;
        return request;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, moonshotJinaBlackForestLabs: true);

    private static void Native(FixtureHost.UpstreamRequest call, string host, string path)
    {
        Assert.Equal(("POST", host, path), (call.Method, call.Host, call.Path));
        Assert.Equal("Bearer " + Key.Value, call.Headers["Authorization"]);
    }
}
