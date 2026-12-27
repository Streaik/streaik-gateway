using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Nodion;
using Streaik.Providers.Occludra;
using Streaik.Providers.OCRSkill;

namespace Streaik.Gateway.Tests;

public sealed class NodionOCRSkillOccludraTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Image = "/v1/images/generations", SdkImage = "/api/images", Edits = "/v1/images/edits";
    private const string Pdf = "data:application/pdf;base64,AQID", Url = "https://documents.example.com/invoice.pdf?token=signed-fixture";
    private const string Native = """{"flags":[null,false,9007199254740993]}""";
    private const string OccludraModels = """
        {"data":[{"id":"vendor/Chat","context_window":32768,"max_output_tokens":2048,"owned_by":"vendor"},
                 {"id":"vendor/Paint","type":"image"}]}
        """;
    private static readonly (string Name, string Value) Nodion = Key("nodion"), Occludra = Key("occludra"), Ocr = Key("ocrskill");

    [Fact]
    public async Task Discovery_uses_only_configured_provider_credentials_and_preserves_catalog_fields()
    {
        await using var host = await Start(call => call.Host switch
        {
            "api.nodion.ai" => NodionCatalog(call, """
                {"data":[{"id":"vendor/Chat","name":"Nodion Chat","description":"Description","context_length":16384,
                          "pricing":{"prompt":"1.25e-6","completion":0.0000025}},
                         {"id":"disabled","active":false}]}
                """),
            "api.nodion.com" => NodionCatalog(call, """{"data":[]}"""),
            "api.aisecuritygateway.ai" => Catalog(call, Occludra, OccludraModels),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Nodion, Occludra, Ocr);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("Nodion Chat", (string?)models["nodion/vendor/Chat"]!["name"]);
        Assert.Equal(16384, (int?)models["nodion/vendor/Chat"]!["context_window"]);
        Assert.Equal(0.00000125m, (decimal?)models["nodion/vendor/Chat"]!["pricing"]!["input"]);
        Assert.Equal(0.0000025m, (decimal?)models["nodion/vendor/Chat"]!["pricing"]!["output"]);
        Assert.DoesNotContain("nodion/disabled", models.Keys);
        Assert.Equal(32768, (int?)models["occludra/vendor/Chat"]!["context_window"]);
        Assert.Equal(2048, (int?)models["occludra/vendor/Chat"]!["max_tokens"]);
        Assert.Equal("image", (string?)models["occludra/vendor/Paint"]!["type"]);
        Assert.Equal("language", (string?)models["ocrskill/ocr"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("nodion", Chat, false)]
    [InlineData("nodion", Chat, true)]
    [InlineData("nodion", Messages, true)]
    [InlineData("nodion", Vercel, true)]
    [InlineData("occludra", Chat, true)]
    [InlineData("occludra", Responses, true)]
    [InlineData("occludra", Messages, false)]
    [InlineData("occludra", Vercel, true)]
    public async Task Text_bridges_preserve_scoped_options_and_wire_metadata(string provider, string route, bool stream)
    {
        var key = Key(provider);
        await using var host = await Start(call =>
        {
            if (provider == "nodion" && call.Method == "GET") return NodionCatalog(call, """{"data":[]}""");
            Assert.Equal(provider == "nodion" ? "api.nodion.ai" : "api.aisecuritygateway.ai", call.Host);
            if (call.Method == "GET") return Catalog(call, key, OccludraModels);
            Assert.Equal(Chat, call.Path);
            Auth(call, key);
            Assert.Equal("vendor/Chat", (string?)call.Body!["model"]);
            Assert.Equal(stream, call.Stream);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["raw_options"]));
            Assert.Null(call.Body["authorization"]);
            Assert.Null(call.Body["unrelated"]);
            return stream ? FixtureHost.Sse("""
                {"id":"r1","object":"chat.completion.chunk","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{"role":"assistant","content":"Native hello"},"finish_reason":null}]}
                """, """
                {"id":"r1","object":"chat.completion.chunk","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"native_diagnostics":{"flags":[null,false,9007199254740993]}}
                """, "[DONE]") : FixtureHost.Json("""
                {"id":"r1","object":"chat.completion","created":1,"model":"vendor/Chat","choices":[{"index":0,"message":{"role":"assistant","content":"Native hello"},"finish_reason":"stop"}],"native_diagnostics":{"flags":[null,false,9007199254740993]}}
                """);
        });
        var body = GatewayTests.Request(route, $"{provider}/vendor/Chat", stream);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse($$$"""
            {"{{{provider}}}":{"model":"forged","stream":{{{(!stream).ToString().ToLowerInvariant()}}},"authorization":"forged","raw_options":{{{Native}}}},"ocrskill":{"unrelated":true}}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), Nodion, Occludra, GatewayTests.AnthropicVersion);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Native hello", result);
        Assert.Contains("native_diagnostics", result);
        Assert.Contains("9007199254740993", result);
        Assert.Single(host.Requests, call => call.Method == "POST");
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task OCR_uses_remote_json_transport_and_preserves_native_pages(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            Auth(call, Ocr);
            Assert.Equal(("POST", "api.ocrskill.com", "/ocr"), (call.Method, call.Host, call.Path));
            Assert.Equal(Url, (string?)call.Body!["document_url"]);
            return FixtureHost.Json("""
                {"pages":[{"index":0,"markdown":"# first page"},{"index":1,"markdown":"second page"}],
                 "trace":{"flags":[null,false,9007199254740993]},"authorization":"fixture-ocrskill"}
                """);
        });
        using var response = await host.PostAsync(route, Document(route, stream, remote: true).ToJsonString(), Ocr, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("first page", wire);
        Assert.Contains("second page", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain(Ocr.Value, wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task OCR_translates_protocol_schemas_and_sends_inline_document_bytes(string route)
    {
        const string schema = """{"type":"object","properties":{"title":{"type":"string"},"total_amount":{"type":["number","null"]}},"required":["title"]}""";
        await using var host = await Start(call =>
        {
            Auth(call, Ocr);
            Assert.Equal(("api.ocrskill.com", "/ocr.json?fields=title%2Ctotal_amount%3F"), (call.Host, call.Path));
            Assert.Equal("application/pdf", call.ContentType);
            Assert.Equal("\u0001\u0002\u0003", call.RawBody);
            return FixtureHost.Json("""{"title":"Receipt","total_amount":1.25,"upstream_field":[null,0]}""");
        });
        var body = Document(route);
        if (route == Chat) body["response_format"] = JsonNode.Parse($$$"""{"type":"json_schema","json_schema":{"name":"receipt","schema":{{{schema}}}}}""");
        else if (route == Messages) body["output_config"] = JsonNode.Parse($$$"""{"format":{"type":"json_schema","schema":{{{schema}}}}}""");
        else
        {
            var format = JsonNode.Parse($$"""{"type":"json_schema","name":"receipt","schema":{{schema}}}""");
            if (route == Vercel) body["response_format"] = format;
            else body["text"] = new JsonObject { ["format"] = format };
        }
        using var response = await host.PostAsync(route, body.ToJsonString(), Ocr, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Receipt", wire);
        Assert.Contains("upstream_field", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OCR_only_submits_latest_turn_documents_once_and_passes_native_fields()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/ocr.json?fields=invoice_date%2Ctotal_amount%3F", call.Path);
            return FixtureHost.Json("""{"invoice_date":"2026-07-26","total_amount":12}""");
        });
        using var result = await host.PostAsync(Chat, $$$"""
            {"model":"ocrskill/ocr","stream":true,"messages":[{"role":"user","content":[{"type":"file","file":{"file_data":"https://old.example.com/skip.pdf"}}]},
             {"role":"assistant","content":"previous"},{"role":"user","content":[{"type":"file","file":{"file_data":"{{{Pdf}}}"}},
              {"type":"file","file":{"file_data":"{{{Url}}}"}}]}],"ocrskill":{"fields":" invoice_date, total_amount? "}}
            """, Ocr);
        Assert.Contains("2026-07-26", await GatewayTests.Success(result));
        Assert.Collection(host.Requests, call => Assert.Equal("application/pdf", call.ContentType),
            call => Assert.Equal(Url, (string?)call.Body!["document_url"]));
    }

    [Fact]
    public async Task OCR_preserves_the_native_inline_markdown_body()
    {
        const string markdown = "# Scanned text\n\n| key | value |\n| --- | --- |";
        await using var host = await Start(call =>
        {
            Assert.Equal("/ocr", call.Path);
            Assert.Equal("application/pdf", call.ContentType);
            return new(HttpStatusCode.OK) { Content = new StringContent(markdown, Encoding.UTF8, "text/markdown") };
        });
        using var response = await host.PostAsync(Chat, Document(Chat).ToJsonString(), Ocr);
        Assert.Equal(markdown, (string?)(await Body(response))["choices"]![0]!["message"]!["content"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OCR_and_image_edit_reject_unsupported_input_before_submitting()
    {
        await using var host = await Start(call => throw new InvalidOperationException(call.Path));
        var invalid = Document(Chat);
        invalid["ocrskill"] = JsonNode.Parse("""{"fields":"unknown?"}""");
        using var badField = await host.PostAsync(Chat, invalid.ToJsonString(), Ocr);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badField.StatusCode);
        using var noKey = await host.PostAsync(Chat, Document(Chat).ToJsonString(), Nodion);
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);
        using var edit = await host.PostAsync(Edits, """
            {"model":"occludra/vendor/Paint","prompt":"change it","images":[{"image_url":"https://images.example.com/photo.png"}]}
            """, Occludra);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(SdkImage, false)]
    [InlineData(Image, false)]
    [InlineData(Image, true)]
    [InlineData(Vercel, true)]
    public async Task Occludra_images_inline_by_default_and_stream_without_repeating_generation(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            if (call.Host == "media.example.com")
            {
                Assert.DoesNotContain("Authorization", call.Headers.Keys);
                Assert.DoesNotContain(Occludra.Name, call.Headers.Keys, StringComparer.OrdinalIgnoreCase);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
            }
            Auth(call, Occludra);
            if (call.Method == "GET") return Catalog(call, Occludra, OccludraModels);
            Assert.Equal(("api.aisecuritygateway.ai", Image), (call.Host, call.Path));
            Assert.Equal("vendor/Paint", (string?)call.Body!["model"]);
            Assert.Equal("b64_json", (string?)call.Body["response_format"]);
            Assert.Null(call.Body["stream"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["native_options"]));
            if (route == SdkImage)
            {
                Assert.Equal("16:9", (string?)call.Body["aspect_ratio"]);
                Assert.Equal(7, (int?)call.Body["seed"]);
            }
            return FixtureHost.Json("""
                {"created":1,"data":[{"url":"https://media.example.com/first.png?token=signed-fixture","native_image":{"detail":1}}],
                 "diagnostics":{"flags":[null,9007199254740993]},"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}
                """);
        });
        const string model = "occludra/vendor/Paint";
        var body = route == Vercel ? GatewayTests.Request(route, model, true) : new JsonObject { ["model"] = model, ["prompt"] = "Paint" };
        if (route == SdkImage) { body["aspectRatio"] = "16:9"; body["seed"] = 7; }
        if (route == Image) body["stream"] = stream;
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse($$$"""{"occludra":{"native_options":{{{Native}}}}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Occludra, Nodion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("diagnostics", wire);
        Assert.DoesNotContain("signed-fixture", wire);
        if (stream) Assert.Contains(route == Vercel ? "tool-output-available" : "image_generation.completed", wire);
        Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Single(host.Requests, call => call.Host == "media.example.com");
    }

    [Fact]
    public async Task Occludra_honors_an_explicit_native_url_without_downloading_it()
    {
        const string url = "https://media.example.com/first.png?token=for-client";
        await using var host = await Start(call =>
        {
            Auth(call, Occludra);
            Assert.Equal(Image, call.Path);
            Assert.Equal("url", (string?)call.Body!["response_format"]);
            return FixtureHost.Json($$$"""{"created":1,"data":[{"url":"{{{url}}}"}]}""");
        });
        using var response = await host.PostAsync(Image, """
            {"model":"occludra/vendor/Paint","prompt":"paint","response_format":"url"}
            """, Occludra);
        Assert.Equal(url, (string?)(await Body(response))["data"]![0]!["url"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Occludra_text_still_works_during_a_model_catalog_outage()
    {
        await using var host = await Start(call => call.Method == "GET"
            ? FixtureHost.Json("""{"error":"temporarily unavailable"}""", HttpStatusCode.ServiceUnavailable)
            : FixtureHost.Reply(call));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "occludra/vendor/Chat", false).ToJsonString(), Occludra);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Collection(host.Requests, get => Assert.Equal("/v1/models", get.Path), post => Assert.Equal(Chat, post.Path));
    }

    private static JsonObject Document(string route, bool stream = false, bool remote = false)
    {
        var value = remote ? Url : Pdf;
        var field = remote ? "file_url" : "file_data";
        var source = remote ? $$"""{"type":"url","url":"{{Url}}"}""" : """{"type":"base64","media_type":"application/pdf","data":"AQID"}""";
        var body = JsonNode.Parse(route switch
        {
            Chat => $$$"""{"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{value}}}"}}]}]}""",
            Responses => $$"""{"input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","{{field}}":"{{value}}"}]}]}""",
            Messages => $$"""{"max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","title":"one.pdf","source":{{source}}}]}]}""",
            _ => $$"""{"messages":[{"id":"latest","role":"user","parts":[{"type":"file","filename":"one.pdf","mediaType":"application/pdf","url":"{{value}}"}]}]}"""
        })!.AsObject();
        body["model"] = "ocrskill/ocr";
        if (route != Vercel) body["stream"] = stream;
        return body;
    }

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static void Auth(FixtureHost.UpstreamRequest call, (string Name, string Value) key)
    {
        Assert.Equal("Bearer " + key.Value, call.Headers["Authorization"]);
        Assert.DoesNotContain(call.Headers.Keys, name => name.StartsWith("X-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
    }

    private static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest call, (string Name, string Value) key, string json)
    {
        Assert.Equal(("GET", "/v1/models"), (call.Method, call.Path));
        Auth(call, key);
        return FixtureHost.Json(json);
    }

    private static HttpResponseMessage NodionCatalog(FixtureHost.UpstreamRequest call, string json)
    {
        Assert.Equal("GET", call.Method);
        Assert.Equal(call.Host == "api.nodion.com" ? "/v2/public/ai/models" : "/v1/models", call.Path);
        Assert.DoesNotContain("Authorization", call.Headers.Keys);
        return FixtureHost.Json(json);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddNodion().AddOCRSkill().AddOccludra().AddStreaikReferences(),
            additionalHttpClients: ["nodion", "ocrskill", "occludra", "occludra-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
