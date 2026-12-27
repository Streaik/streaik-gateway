using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Streaik.Gateway.Tests;

public sealed class BrainiallIonosNarakeetTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string IonosHost = "openai.inference.de-txl.ionos.com";
    private const string NarakeetHost = "api.narakeet.com";
    private const string ImageModel = "black-forest-labs/FLUX.1-schnell";
    private const string OcrModel = "lightonai/LightOnOCR-2-1B";
    private const string Raw = """{"nested":[null,{"number":3}],"flag":false}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscoveryUsesProviderCredentialsAndPreservesNestedIds(bool bareArray)
    {
        const string ionosModels = """[{"id":"vendor/chat"},{"id":"black-forest-labs/FLUX.1-schnell"},{"id":"BAAI/bge-m3"},{"id":"BAAI/bge-reranker-v2-m3"},{"id":"lightonai/LightOnOCR-2-1B","type":"ocr"}]""";
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.brainiall.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"org"}]}"""),
            (IonosHost, "/v1/models") => FixtureHost.Json(bareArray ? ionosModels : $$"""{"data":{{ionosModels}}}"""),
            (NarakeetHost, "/voices") => FixtureHost.Json("""[{"name":"amy"},{"name":"amy"},{"name":"joe"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("brainiall"), Key("ionos"), Key("narakeet"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("org", (string?)models["brainiall/vendor/Model"]!["owned_by"]);
        Assert.Equal("language", (string?)models["ionos/vendor/chat"]!["type"]);
        Assert.Equal("image", (string?)models[$"ionos/{ImageModel}"]!["type"]);
        Assert.Equal("embedding", (string?)models["ionos/BAAI/bge-m3"]!["type"]);
        Assert.Equal("reranking", (string?)models["ionos/BAAI/bge-reranker-v2-m3"]!["type"]);
        var ocr = models[$"ionos/{OcrModel}"]!;
        Assert.Equal("language", (string?)ocr["type"]);
        Assert.Equal("LightOnOCR-2-1B", (string?)ocr["name"]);
        Assert.Contains("Markdown", (string?)ocr["description"]);
        Assert.Equal(16_384, (int?)ocr["context_window"]);
        Assert.Equal(0.00000017m, (decimal?)ocr["pricing"]!["input"]);
        Assert.Equal(0.00000033m, (decimal?)ocr["pricing"]!["output"]);
        Assert.Equal("speech", (string?)models["narakeet/amy"]!["type"]);
        Assert.Equal("speech", (string?)models["narakeet/joe"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal("Bearer fixture-brainiall", host.Requests.Single(r => r.Host == "api.brainiall.com").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-ionos", host.Requests.Single(r => r.Host == IonosHost).Headers["Authorization"]);
        Assert.Equal("fixture-narakeet", host.Requests.Single(r => r.Host == NarakeetHost).Headers["x-api-key"]);
    }

    [Theory]
    [InlineData("brainiall", Chat, false)]
    [InlineData("brainiall", Chat, true)]
    [InlineData("brainiall", Responses, false)]
    [InlineData("brainiall", Responses, true)]
    [InlineData("brainiall", Messages, false)]
    [InlineData("brainiall", Messages, true)]
    [InlineData("brainiall", Vercel, true)]
    [InlineData("ionos", Chat, false)]
    [InlineData("ionos", Chat, true)]
    [InlineData("ionos", Responses, true)]
    [InlineData("ionos", Messages, false)]
    [InlineData("ionos", Messages, true)]
    [InlineData("ionos", Vercel, true)]
    public async Task ChatUsesOnlyTheCompatibleUpstreamAndKeepsNativeJson(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Stream ? FixtureHost.Sse($$"""
            {"id":"chat_1","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"trace":{{Raw}}}
            """, "[DONE]") : FixtureHost.Json($$"""
            {"id":"chat_1","created":1,"model":"vendor/Model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"trace":{{Raw}}}
            """));
        var input = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var native = new JsonObject { ["native"] = JsonNode.Parse(Raw), ["model"] = "wrong", ["stream"] = !stream, ["authorization"] = "wrong" };
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = native };
        else input[provider] = native;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains($"\"trace\":{Raw}", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "ionos" ? IonosHost : "api.brainiall.com", sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("vendor/Model", (string?)sent.Body["model"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));
    }

    [Fact]
    public async Task IonosNativeResponsesOmitTransportFieldsAndReplayFunctionItems()
    {
        const string call = """{"type":"function_call","call_id":"call_abc123","name":"weather","arguments":"{\"city\":\"Berlin\"}","trace":{"keep":[1,null]}}""";
        await using var host = await Start(request => request.Body!["input"] is JsonArray ? FixtureHost.Json("""
            {"id":"resp_2","object":"response","created_at":2,"model":"vendor/Model","status":"incomplete",
             "incomplete_details":{"reason":"max_output_tokens"},"output":[{"type":"message","id":"msg_1","role":"assistant",
             "content":[{"type":"output_text","text":"Berlin is"}]}],"usage":{"input_tokens":8,"output_tokens":2,"total_tokens":10}}
            """) : FixtureHost.Json($$"""
            {"id":"resp_1","object":"response","created_at":1,"model":"vendor/Model","status":"completed","output":[
              {"type":"reasoning","id":"rs_1","content":[{"type":"reasoning_text","text":"Check the weather."}]},{{call}}],"trace":{{Raw}}}
            """));
        var input = JsonNode.Parse("""
            {"model":"ionos/vendor/Model","input":"Weather in Berlin?","instructions":"Be concise.","stream":false,"store":false,"background":false,
             "tools":[{"type":"function","name":"weather","parameters":{"type":"object"}}],"tool_choice":"auto","ionos":{"native":{"enable":true}}}
            """)!.AsObject();
        using var first = await host.PostAsync(Responses, input.ToJsonString(), Key("ionos"));
        var firstBody = await Body(first);
        Assert.Equal("Check the weather.", (string?)firstBody["output"]![0]!["content"]![0]!["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), firstBody["trace"]));
        var returnedCall = firstBody["output"]![1]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(call), returnedCall));
        var initial = Assert.Single(host.Requests);
        Assert.Equal(Responses, initial.Path);
        Assert.Equal("Weather in Berlin?", (string?)initial.Body!["input"]);
        Assert.Equal("Be concise.", (string?)initial.Body["instructions"]);
        Assert.Equal("weather", (string?)initial.Body["tools"]![0]!["name"]);
        Assert.True((bool?)initial.Body["native"]!["enable"]);

        input["input"] = new JsonArray(JsonNode.Parse("""{"role":"user","content":"Weather in Berlin?"}"""), returnedCall.DeepClone(),
            JsonNode.Parse("""{"type":"function_call_output","call_id":"call_abc123","output":"{\"temperature_c\":18}"}"""));
        input["tool_choice"] = "none";
        input["max_output_tokens"] = 2;
        using var second = await host.PostAsync(Responses, input.ToJsonString(), Key("ionos"));
        var secondBody = await Body(second);
        Assert.Equal("incomplete", (string?)secondBody["status"]);
        Assert.Equal("max_output_tokens", (string?)secondBody["incomplete_details"]!["reason"]);
        Assert.Equal("Berlin is", (string?)secondBody["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal(10, (int?)secondBody["usage"]!["total_tokens"]);
        Assert.Equal(2, host.Requests.Count);
        foreach (var sent in host.Requests)
        {
            Assert.Equal(Responses, sent.Path);
            Assert.Equal(IonosHost, sent.Host);
            Assert.Equal("Bearer fixture-ionos", sent.Headers["Authorization"]);
            Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
            foreach (var name in new[] { "stream", "store", "background", "previous_response_id", "conversation", "messages" })
                Assert.False(sent.Body!.AsObject().ContainsKey(name));
        }
        var replay = host.Requests.Last().Body!;
        Assert.Equal("none", (string?)replay["tool_choice"]);
        Assert.True(JsonNode.DeepEquals(returnedCall, replay["input"]![1]));
        Assert.Equal("call_abc123", (string?)replay["input"]![2]!["call_id"]);
        Assert.Equal("{\"temperature_c\":18}", (string?)replay["input"]![2]!["output"]);
    }

    [Theory]
    [InlineData("\"store\":true", "inline history")]
    [InlineData("\"background\":true", "inline history")]
    [InlineData("\"previous_response_id\":\"resp_1\"", "inline history")]
    [InlineData("\"conversation\":\"conv_1\"", "inline history")]
    [InlineData("\"tools\":[{\"type\":\"web_search\"}]", "function tools")]
    [InlineData("\"tool_choice\":\"required\"", "tool_choice")]
    [InlineData("\"tool_choice\":{\"type\":\"function\",\"name\":\"weather\"}", "tool_choice")]
    public async Task IonosNativeResponsesRejectUnsupportedControls(string option, string error)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected request."));
        using var response = await host.PostAsync(Responses, $$"""{"model":"ionos/vendor/Model","input":"hello",{{option}} }""", Key("ionos"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(error, await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task IonosNativeResponsesPassImagePartsAndFailedStatusThrough()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"id":"resp_failed","model":"Qwen/Qwen3.5-9B","status":"failed","output":[],
             "error":{"code":"server_error","message":"Could not process the image."}}
            """));
        using var response = await host.PostAsync(Responses, """
            {"model":"ionos/Qwen/Qwen3.5-9B","input":[{"role":"user","content":[
               {"type":"input_text","text":"Explain the diagram."},{"type":"input_image","image_url":"data:image/webp;base64,AQID"}]}]}
            """, Key("ionos"));
        var result = await Body(response);
        Assert.Equal("failed", (string?)result["status"]);
        Assert.Equal("server_error", (string?)result["error"]!["code"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Responses, sent.Path);
        Assert.Equal("data:image/webp;base64,AQID", (string?)sent.Body!["input"]![0]!["content"]![1]!["image_url"]);
    }

    [Theory]
    [InlineData(Chat, "https://files.example.test/scan.png")]
    [InlineData(Responses, "data:image/png;base64,AQID")]
    public async Task IonosOcrSendsImagesThroughChatCompletions(string route, string image)
    {
        await using var host = await Start(_ => OcrPage("# Scanned text"));
        var input = route == Chat ? $$$"""
            {"model":"ionos/{{{OcrModel}}}","max_tokens":42,"messages":[{"role":"user","content":[
             {"type":"text","text":"Summarize instead"},{"type":"image_url","image_url":{"url":"{{{image}}}"}}]}]}
            """ : $$"""
            {"model":"ionos/{{OcrModel}}","max_output_tokens":42,"input":[{"role":"user","content":[{"type":"input_image","image_url":"{{image}}"}]}]}
            """;
        using var response = await host.PostAsync(route, input, Key("ionos"));
        Assert.Contains("# Scanned text", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        Assert.False(sent.Stream);
        Assert.Equal(OcrModel, (string?)sent.Body!["model"]);
        Assert.Equal(42, (int?)sent.Body["max_tokens"]);
        Assert.Equal(image, OcrImage(sent));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Vercel)]
    public async Task IonosOcrRendersPdfPagesInOrderAndCombinesMarkdown(string route)
    {
        var twoPages = Pdf(2);
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.False(request.Stream);
            var url = OcrImage(request);
            const string prefix = "data:image/jpeg;base64,";
            Assert.StartsWith(prefix, url);
            using var raster = SKBitmap.Decode(Convert.FromBase64String(url[prefix.Length..]));
            Assert.Equal(400, raster.Width);
            Assert.Equal(200, raster.Height);
            var pixel = raster.GetPixel(10, 10);
            return pixel.Red > pixel.Blue ? OcrPage("# First page", 10, 3) : OcrPage("| Second page |", 20, 4);
        });
        using var response = await host.PostAsync(route, OcrPdfInput(route, twoPages), Key("ionos"));
        var wire = await GatewayTests.Success(response);
        Assert.Equal(2, host.Requests.Count);
        Assert.Contains("# First page\\n\\n| Second page |", wire);
        if (route == Chat)
        {
            var json = JsonNode.Parse(wire)!;
            Assert.Equal(30, (int?)json["usage"]!["prompt_tokens"]);
            Assert.Equal(7, (int?)json["usage"]!["completion_tokens"]);
            Assert.Equal(37, (int?)json["usage"]!["total_tokens"]);
        }
    }

    [Fact]
    public async Task IonosOcrRejectsInvalidAndOversizedPdfsBeforeCallingProvider()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected request."));
        using var invalid = await host.PostAsync(Chat, OcrPdfInput(Chat, "JVBERg=="), Key("ionos"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var oversized = await host.PostAsync(Chat, OcrPdfInput(Chat, Pdf(101)), Key("ionos"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var remote = await host.PostAsync(Chat, """
            {"model":"ionos/lightonai/LightOnOCR-2-1B","messages":[{"role":"user","content":[
               {"type":"file","file":{"filename":"scan.pdf","file_data":"https://files.example.test/scan.pdf"}}]}]}
            """, Key("ionos"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, remote.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task IonosOcrRejectsAnEncodedImageThatExceedsTheWireBodyLimit()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected request."));
        var b64 = new string('A', 16 * 1024 * 1024); // 12 MiB decoded, plus JSON overhead on the wire.
        using var response = await host.PostAsync(Chat, $$$"""
            {"model":"ionos/{{{OcrModel}}}","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,{{{b64}}}"}}]}]}
            """, Key("ionos"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task IonosOcrPreservesUpstreamErrors()
    {
        await using var host = await Start(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("""{"error":{"message":"OCR temporarily unavailable","code":"RESOURCE_LIMIT_ERROR"}}""", System.Text.Encoding.UTF8, "application/json")
        });
        using var response = await host.PostAsync(Chat, OcrPdfInput(Chat, Pdf(1)), Key("ionos"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("OCR temporarily unavailable", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static string OcrPdfInput(string route, string pdf) => route switch
    {
        Chat => $$$"""
            {"model":"ionos/{{{OcrModel}}}","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"scan.pdf","file_data":"data:application/pdf;base64,{{{pdf}}}"}}]}]}
            """,
        Responses => $$"""
            {"model":"ionos/{{OcrModel}}","input":[{"role":"user","content":[{"type":"input_file","filename":"scan.pdf","file_data":"data:application/pdf;base64,{{pdf}}"}]}]}
            """,
        _ => $$"""
            {"model":"ionos/{{OcrModel}}","messages":[{"id":"u1","role":"user","parts":[{"type":"file","filename":"scan.pdf","mediaType":"application/pdf","url":"data:application/pdf;base64,{{pdf}}"}]}]}
            """
    };

    private static string OcrImage(FixtureHost.UpstreamRequest sent)
    {
        var message = Assert.Single(sent.Body!["messages"]!.AsArray())!;
        Assert.Equal("user", (string?)message["role"]);
        var part = Assert.Single(message["content"]!.AsArray())!;
        Assert.Equal("image_url", (string?)part["type"]);
        return (string)part["image_url"]!["url"]!;
    }

    private static HttpResponseMessage OcrPage(string markdown, int input = 10, int output = 3) => FixtureHost.Json($$"""
        {"id":"chat_page","created":1,"model":"{{OcrModel}}","choices":[{"index":0,"message":{"role":"assistant","content":"{{markdown}}"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":{{input}},"completion_tokens":{{output}},"total_tokens":{{input + output}} } }
        """);

    private static string Pdf(int pages)
    {
        using var stream = new MemoryStream();
        using var document = SKDocument.CreatePdf(stream);
        for (var index = 0; index < pages; index++)
        {
            document.BeginPage(144, 72).Clear(index % 2 == 0 ? SKColors.Red : SKColors.Blue);
            document.EndPage();
        }
        document.Close();
        return Convert.ToBase64String(stream.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IonosEmbeddingsKeepRequestOptionsAndRawDiagnostics(bool sdk)
    {
        await using var host = await Start(_ => WithDiagnostics(FixtureHost.Json($$"""
            {"object":"list","model":"vendor/embed","data":[{"index":0,"object":"embedding","embedding":[0.25,0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2},"trace":{{Raw}}}
            """)));
        using var response = await host.PostAsync(sdk ? "/api/embeddings" : "/v1/embeddings", sdk ? $$"""
            {"model":"ionos/vendor/embed","values":["hello"],"providerOptions":{"ionos":{"input":["wrong"],"native":{{Raw}} } } }
            """ : $$"""
            {"model":"ionos/vendor/embed","input":["hello"],"ionos":{"input":["wrong"],"native":{{Raw}} } }
            """, Key("ionos"));
        var body = await Body(response);
        if (sdk)
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), body["response"]!["body"]!["trace"]));
            Assert.Contains("request-1", body["response"]!["headers"]!.ToJsonString());
        }
        else
        {
            // The fixed OpenAI embedding response has no extension data or raw metadata slot.
            Assert.Equal("ionos/vendor/embed", (string?)body["model"]);
            Assert.Equal(0.25, (double?)body["data"]![0]!["embedding"]![0]);
            Assert.Null(body["trace"]);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", sent.Path);
        Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
        Assert.Equal("hello", (string?)sent.Body["input"]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));
    }

    [Fact]
    public async Task IonosRerankKeepsMultimodalDocumentsAndRawResults()
    {
        await using var host = await Start(_ => WithDiagnostics(FixtureHost.Json($$"""
            {"id":"rerank_1","results":[{"index":0,"relevance_score":0.1},{"index":1,"relevance_score":0.9}],"trace":{{Raw}}}
            """)));
        using var response = await host.PostAsync("/api/rerank", $$"""
            {"model":"ionos/vendor/rerank","query":"search","topN":1,"documents":{"type":"text","values":["plain",{"content":[{"type":"text","text":"rich"}]}]},
             "providerOptions":{"ionos":{"native":{{Raw}},"documents":["wrong"],"TOP_N":9} } }
            """, Key("ionos"));
        var body = await Body(response);
        Assert.Equal(1, (int?)Assert.Single(body["ranking"]!.AsArray())!["index"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), body["providerMetadata"]!["ionos"]!["trace"]));
        Assert.Equal(2, body["response"]!["body"]!["results"]!.AsArray().Count);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/rerank", sent.Path);
        Assert.Equal("rich", (string?)sent.Body!["documents"]![1]!["content"]![0]!["text"]);
        Assert.Equal(1, (int?)sent.Body["top_n"]);
        Assert.Null(sent.Body["TOP_N"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));
    }

    [Fact]
    public async Task IonosImageGenerationKeepsNativeSettingsAndRoutesImageModelsAwayFromChat()
    {
        await using var host = await Start(_ => Art());
        using var response = await host.PostAsync("/api/images", $$"""
            {"model":"ionos/{{ImageModel}}","prompt":"draw","size":"512x768","providerOptions":{"ionos":{"native":{{Raw}},"prompt":"wrong","outputFormat":"webp"} } }
            """, Key("ionos"));
        var body = await Body(response);
        Assert.Equal("data:image/webp;base64,AQID", (string?)body["images"]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), body["providerMetadata"]!["ionos"]!["data"]![0]!["trace"]));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(IonosHost, sent.Host);
        Assert.Equal("/v1/images/generations", sent.Path);
        Assert.Equal("draw", (string?)sent.Body!["prompt"]);
        Assert.Equal("512*768", (string?)sent.Body["size"]);
        Assert.Equal("webp", (string?)sent.Body["output_format"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native"]));

        using var chat = await host.PostAsync(Responses, $$"""{"model":"ionos/{{ImageModel}}","input":"draw"}""", Key("ionos"));
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.All(host.Requests, request => Assert.Equal("/v1/images/generations", request.Path));
    }

    [Fact]
    public async Task IonosTurnsABatchIntoOneCompletionEventPerImage()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"created":1,"data":[{"b64_json":"AQID"},{"b64_json":"BAUG"}]}
            """));
        using var response = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"ionos/{{ImageModel}}","prompt":"draw","stream":true,"n":2}
            """, Key("ionos"));
        var sse = await GatewayTests.Success(response);
        Assert.Contains("AQID", sse);
        Assert.Contains("BAUG", sse);
        Assert.Equal(2, sse.Split('\n').Count(line => line.TrimEnd('\r') == "event: image_generation.completed"));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(2, (int?)sent.Body!["n"]);
        Assert.Null(sent.Body["stream"]);
    }

    [Fact]
    public async Task IonosImageEditSendsOneSourceAndMaskAsMultipartAndFramesTheResult()
    {
        await using var host = await Start(_ => Art());
        using var response = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"ionos/{{ImageModel}}","prompt":"edit","stream":true,"images":[{"image_url":"https://example.test/picture.png"}],
             "mask":{"image_url":"data:image/png;base64,BAUG"},"ionos":{"native":{{Raw}},"url":"wrong","mask_image":"wrong"} }
            """, Key("ionos"));
        var sse = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", sse);
        Assert.Contains($"\"trace\":{Raw}", sse);
        Assert.DoesNotContain("partial_image", sse);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/images/edits", sent.Path);
        Assert.Contains("https://example.test/picture.png", sent.RawBody!);
        Assert.Contains("data:image/png;base64,BAUG", sent.RawBody!);
        Assert.Contains("1024*1024", sent.RawBody!);
        Assert.Contains(Raw, sent.RawBody!);
        Assert.DoesNotContain("wrong", sent.RawBody!);

        using var invalid = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"ionos/{{ImageModel}}","prompt":"edit","images":[{"image_url":"https://example.test/one.png"},{"image_url":"https://example.test/two.png"}]}
            """, Key("ionos"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task NarakeetDirectSpeechKeepsQueryOptionsAndOnlySafeHeaders()
    {
        await using var host = await Start(_ => WithDiagnostics(Audio()));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"narakeet/amy","text":"hello","outputFormat":"m4a","voice":"voice 2","speed":1.25,
             "providerOptions":{"narakeet":{"voice":"wrong","VOICE-SPEED":7,"voice-volume":"soft & low","future":false,"x-api-key":"wrong"}}}
            """, Key("narakeet"));
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.Equal("audio/mp4", (string?)body["audio"]!["mediaType"]);
        var headers = body["providerMetadata"]!["narakeet"]!["headers"]!.ToJsonString();
        Assert.Contains("request-1", headers);
        Assert.DoesNotContain("private-cookie", headers);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(NarakeetHost, sent.Host);
        Assert.StartsWith("/text-to-speech/m4a?", sent.Path);
        Assert.Contains("voice=voice%202", sent.Path);
        Assert.Contains("voice-speed=1.25", sent.Path);
        Assert.Contains("voice-volume=soft%20%26%20low", sent.Path);
        Assert.Contains("future=false", sent.Path);
        Assert.DoesNotContain("wrong", sent.Path);
        Assert.Equal("hello", sent.RawBody);
        Assert.Equal("application/octet-stream", sent.Headers["Accept"]);
        Assert.Equal("fixture-narakeet", sent.Headers["x-api-key"]);
    }

    [Theory]
    [InlineData("/v1/audio/speech", """{"model":"narakeet/amy","input":"hello","stream_format":"sse"}""", "speech.audio.done")]
    [InlineData("/api/speech/stream", """{"model":"narakeet/amy","text":[{"text":"hel"},{"text":"lo"}]}""", "\"type\":\"finish\"")]
    [InlineData(Responses, """{"model":"narakeet/amy","input":"hello"}""", "AQID")]
    [InlineData(Messages, """{"model":"narakeet/amy","messages":[{"role":"user","content":"hello"}],"max_tokens":16}""", "AQID")]
    public async Task NarakeetUsesExistingSpeechFramingAndFileAdapters(string route, string input, string marker)
    {
        await using var host = await Start(_ => Audio());
        using var response = await host.PostAsync(route, input, Key("narakeet"), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(marker, wire);
        Assert.Contains("AQID", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/text-to-speech/mp3?voice=amy", sent.Path);
        Assert.Equal("hello", sent.RawBody);
    }

    [Theory]
    [InlineData("wav", 1)]
    [InlineData("mp3", 513)] // 513 two-byte characters exceed the 1024-byte direct limit.
    public async Task NarakeetPollsAndDownloadsWithoutForwardingCredentials(string format, int characters)
    {
        await using var host = await Start(request => (request.Host, request.Method, request.Path) switch
        {
            (NarakeetHost, "POST", _) => FixtureHost.Json("""{"statusUrl":"https://api.narakeet.com/status?token=signed-status"}"""),
            (NarakeetHost, "GET", "/status?token=signed-status") => FixtureHost.Json($$"""
                {"finished":true,"succeeded":true,"result":"https://assets.example.test/voice?token=signed-asset","trace":{{Raw}}}
                """),
            ("assets.example.test", "GET", "/voice?token=signed-asset") => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        var text = new string('é', characters);
        var input = new JsonObject { ["model"] = "narakeet/amy", ["text"] = text, ["outputFormat"] = format };
        using var response = await host.PostAsync("/api/speech", input.ToJsonString(), Key("narakeet"));
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), body["providerMetadata"]!["narakeet"]!["status"]!["trace"]));
        Assert.DoesNotContain("signed-asset", body.ToJsonString());
        var sent = host.Requests.ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Equal(text, sent[0].RawBody);
        Assert.False(sent[0].Headers.ContainsKey("Accept"));
        Assert.Equal("fixture-narakeet", sent[0].Headers["x-api-key"]);
        Assert.All(sent.Skip(1), request => Assert.False(request.Headers.ContainsKey("x-api-key")));
    }

    [Fact]
    public async Task NarakeetRejectsUnsupportedSseAndUnsafeFollowUpUrls()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"statusUrl":"https://127.0.0.1/private"}"""));
        using var wavStream = await host.PostAsync("/v1/audio/speech", """
            {"model":"narakeet/amy","input":"hello","response_format":"wav","stream_format":"sse"}
            """, Key("narakeet"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wavStream.StatusCode);
        Assert.Empty(host.Requests);

        using var unsafePoll = await host.PostAsync("/v1/audio/speech", """
            {"model":"narakeet/amy","input":"hello","response_format":"wav"}
            """, Key("narakeet"));
        Assert.Equal(HttpStatusCode.BadGateway, unsafePoll.StatusCode);
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage Art() => FixtureHost.Json($$"""
        {"created":1,"data":[{"b64_json":"AQID","trace":{{Raw}}}]}
        """);

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }
    };

    private static HttpResponseMessage WithDiagnostics(HttpResponseMessage response)
    {
        response.Headers.Add("x-request-id", "request-1");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "private-cookie=value");
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, brainiallIonosNarakeet: true);

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
