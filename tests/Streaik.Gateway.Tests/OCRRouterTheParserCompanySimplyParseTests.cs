using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Streaik.Providers.OCRRouter;
using Streaik.Providers.SimplyParse;
using Streaik.Providers.TheParserCompany;

namespace Streaik.Gateway.Tests;

public sealed class OCRRouterTheParserCompanySimplyParseTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Router = "ocrrouter", Parser = "theparsercompany", Simply = "simplyparse";
    private const string Pdf = "data:application/pdf;base64,AQID", Url = "https://source.example/invoice.pdf?sig=private-url";
    private const string ParserUpload = "/ocr/v1/async/upload", ParserStatus = "/ocr/v1/parser-job/status", ParserResult = "/ocr/v1/parser-job/result";
    private const string SimplyUpload = "/dapi/v1/parser/Configured-123/parse/async", SimplyDocument = "/dapi/v1/parser/Configured-123/document/doc-1";

    [Fact]
    public async Task Models_discover_available_OCRRouter_models_and_do_not_list_SimplyParse_templates()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("GET", "api.ocrrouter.ai", "/v1/models"), (request.Method, request.Host, request.Path));
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""
                {"data":[{"id":"vendor/DocV2","name":"Doc V2","provider":"Vendor","available":true,"credits_per_page":25},
                         {"id":"vendor/offline","available":false},{"id":"auto","available":true}]}
                """);
        });
        using var response = await host.GetAsync("/v1/models", Key(Router), Key(Parser), Key(Simply));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Single(models, model => (string?)model!["id"] == "ocrrouter/auto");
        Assert.Contains(models, model => (string?)model!["id"] == "ocrrouter/vendor/DocV2" && (string?)model["type"] == "language");
        Assert.Contains(models, model => (string?)model!["id"] == "theparsercompany/ocr");
        Assert.DoesNotContain(models, model => ((string?)model!["id"])?.StartsWith("simplyparse/", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(models, model => (string?)model!["id"] == "ocrrouter/vendor/offline");
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false, false)]
    [InlineData(Responses, true, true)]
    [InlineData(Messages, false, true)]
    [InlineData(Vercel, true, false)]
    public async Task OCRRouter_preserves_native_routing_Markdown_and_structured_results(string route, bool stream, bool structured)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "api.ocrrouter.ai", "/v1/ocr"), (request.Method, request.Host, request.Path));
            Assert.Equal("Bearer " + Key(Router).Value, request.Headers["Authorization"]);
            Assert.Null(request.Body!["callback_url"]);
            Assert.Null(request.Body["async"]);
            Assert.Equal(structured ? "json" : "markdown", (string?)request.Body["format"]);
            Assert.Equal(structured ? "vendor/DocV2" : "auto", (string?)request.Body["model"]);
            if (structured)
            {
                Assert.Equal(Url, (string?)request.Body["file_url"]);
                Assert.Null(request.Body["file_base64"]);
                Assert.Equal("1-2,4", (string?)request.Body["pages"]);
                return FixtureHost.Json("""
                    {"id":"real-request","model":"vendor/DocV2","format":"json","pages":[{"index":1,"blocks":[{"type":"table","rows":[["Parsed item"]]}]}],
                     "usage":{"pages":1,"credits":14,"cached":false}}
                    """);
            }
            Assert.Equal(Pdf, (string?)request.Body["file_base64"]);
            Assert.Equal("fastest", (string?)request.Body["route"]);
            Assert.Equal("invoice", (string?)request.Body["document_type"]);
            Assert.Equal("vendor/Backup", (string?)request.Body["fallbacks"]![0]);
            return FixtureHost.Json("""
                {"id":"real-request","model":"vendor/DocV2","format":"markdown","markdown":"# OCR Markdown",
                 "fields":null,"fields_error":"Extraction failed, OCR retained", "attempts":[{"model":"vendor/DocV2","ok":true}],
                 "usage":{"pages":1,"credits":14,"extraction_credits":0,"cached":false}}
                """);
        });
        var body = Document(route, structured ? "ocrrouter/vendor/DocV2" : "ocrrouter/auto", stream, structured);
        Options(body, route, Router, structured ? """{"format":"json","pages":"1-2,4"}""" : """
            {"route":"fastest","document_type":"invoice","fallbacks":["vendor/Backup"],"model":"ignored","async":true,"callback_url":"https://ignored.example"}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(Router));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(structured ? "Parsed item" : "OCR Markdown", wire);
        Assert.Contains("credits", wire);
        Assert.Contains("vendor/DocV2", wire);
        Assert.DoesNotContain("private-url", wire);
        if (!structured) Assert.Contains("fields_error", wire);
        if (route == Vercel) Assert.Contains("ocrrouter_ocr", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OCRRouter_can_reuse_a_native_file_ID_without_an_attachment()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("file_1", (string?)request.Body!["file_id"]);
            Assert.Null(request.Body["file_base64"]);
            Assert.Null(request.Body["file_url"]);
            return FixtureHost.Json("""{"markdown":"Saved document"}""");
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"ocrrouter/auto","messages":[{"role":"user","content":"Read the uploaded file"}],"ocrrouter":{"file_id":"file_1"}}
            """, Key(Router));
        Assert.Contains("Saved document", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Vercel_OCR_replay_never_resubmits_historical_attachments_or_tool_results()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Pdf, (string?)request.Body!["file_base64"]);
            Assert.Equal("one.pdf", (string?)request.Body["filename"]);
            return FixtureHost.Json("""{"markdown":"New document only"}""");
        });
        var body = Document(Vercel, "ocrrouter/auto");
        body["messages"]!.AsArray().Insert(0, JsonNode.Parse("""
            {"id":"earlier","role":"user","parts":[{"type":"file","mediaType":"application/pdf","filename":"old.pdf","url":"data:application/pdf;base64,BAUG"}]}
            """));
        body["messages"]!.AsArray().Insert(1, JsonNode.Parse("""
            {"id":"previous-result","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"ocrrouter_ocr","toolCallId":"ocrrouter-ocr-earlier",
              "state":"output-available","providerExecuted":true,"input":{},"output":{"structuredContent":{"markdown":"Old result"}}}]}
            """));
        using var response = await host.PostAsync(Vercel, body.ToJsonString(), Key(Router));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("New document only", wire);
        Assert.DoesNotContain("Old result", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task The_Parser_Company_polls_once_per_status_and_returns_only_completed_pages(string route, bool stream)
    {
        var statusReads = 0;
        var resultReads = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("ocr.parser.company", request.Host);
            Assert.Equal(Key(Parser).Value, request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            if (request.Path == ParserUpload)
            {
                Assert.Equal("POST", request.Method);
                Assert.Equal("one-logical-upload", request.Headers["Idempotency-Key"]);
                Assert.StartsWith("multipart/form-data;", request.ContentType);
                Assert.Contains("name=file", request.RawBody);
                Assert.Contains("name=max_tokens", request.RawBody);
                Assert.Contains("\r\n63\r\n", request.RawBody);
                Assert.DoesNotContain("callback_url", request.RawBody);
                return FixtureHost.Json("""{"job_id":"parser-job","message":"UPSTREAM QUEUE ONLY"}""", HttpStatusCode.Accepted);
            }
            Assert.Equal("GET", request.Method);
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            if (request.Path == ParserStatus)
                return ++statusReads == 1 ? FixtureHost.Json("""{"job_id":"parser-job","status":"billing_pending","message":"UPSTREAM QUEUE ONLY"}""")
                    : FixtureHost.Json("""{"job_id":"parser-job","status":"completed","result_url":"https://foreign.example/never-follow"}""");
            Assert.Equal(ParserResult, request.Path);
            if (++resultReads == 1) return Text(HttpStatusCode.Conflict, "Result not complete", retryAfter: "0");
            return FixtureHost.Json("""
                {"job_id":"parser-job","aggregate_confidence":0.91,"processing_time_ms":500,
                 "pages":[{"page_number":1,"confidence":0.91,"markdown":"# Parsed page","blocks":[{"type":"table","cells":[{"text":"Cell value","bbox":{"x1":0,"y1":0,"x2":1,"y2":1}}]}]}]}
                """);
        });
        var body = Document(route, "theparsercompany/ocr", stream);
        Options(body, route, Parser, """{"max_tokens":63,"callback_url":"https://never-send.example","async":false}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(Parser), ("Idempotency-Key", "one-logical-upload"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Parsed page", wire);
        Assert.Contains("Cell value", wire);
        Assert.Contains("aggregate_confidence", wire);
        Assert.DoesNotContain("UPSTREAM QUEUE ONLY", wire);
        Assert.DoesNotContain("never-follow", wire);
        Assert.DoesNotContain(Key(Parser).Value, wire);
        Assert.Equal(new[] { ParserUpload, ParserStatus, ParserStatus, ParserResult, ParserResult }, host.Requests.Select(request => request.Path));
        if (route == Vercel) Assert.Contains("theparsercompany_ocr", wire);
    }

    [Theory]
    [InlineData(Chat, true, false)]
    [InlineData(Responses, true, false)]
    [InlineData(Messages, false, true)]
    [InlineData(Vercel, true, true)]
    public async Task SimplyParse_polls_the_configured_slug_and_keeps_native_entries_and_cost(string route, bool stream, bool linked)
    {
        var reads = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("api.simplyparse.com", request.Host);
            Assert.Equal("Token " + Key(Simply).Value, request.Headers["Authorization"]);
            if (request.Path == SimplyUpload)
            {
                Assert.Equal("POST", request.Method);
                Assert.StartsWith("multipart/form-data;", request.ContentType);
                Assert.Contains(linked ? "name=file_url" : "filename=one.pdf", request.RawBody);
                if (linked) Assert.Contains(Url, request.RawBody);
                Assert.Contains("name=has_multiple_entries", request.RawBody);
                Assert.Contains("\r\ntrue\r\n", request.RawBody);
                Assert.DoesNotContain("callback_url", request.RawBody);
                return FixtureHost.Json("""{"status":"success","code":"document_queued","data":{"document_id":"doc-1","job_id":"private-job"}}""");
            }
            Assert.Equal(("GET", SimplyDocument), (request.Method, request.Path));
            if (++reads == 1) return FixtureHost.Json("""{"status":"success","code":"no_parsed_data","data":{"status":"processing","entries":[]}}""");
            return FixtureHost.Json("""
                {"status":"success","code":"document_retrieved","data":{"document_id":"doc-1","status":"completed",
                 "entries":[{"id":"entry-1","status":"completed","cost":2.25,"cost_currency":"INR","is_valid":false,
                   "parsed_data":{"invoice_number":"INV-999"},"validation_errors":[{"field":"tax","message":"Expected tax"}]},
                  {"id":"entry-2","status":"duplicate","cost":null,"cost_currency":null,"parsed_data":{"invoice_number":"INV-1000"}}]}}
                """);
        });
        var body = Document(route, "simplyparse/Configured-123", stream, linked);
        Options(body, route, Simply, """{"has_multiple_entries":true,"slug":"ignored","callback_url":"https://never-send.example"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(Simply));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("INV-999", wire);
        Assert.Contains("INV-1000", wire);
        Assert.Contains("Expected tax", wire);
        Assert.Contains("2.25", wire);
        Assert.Contains("INR", wire);
        Assert.DoesNotContain("private-job", wire);
        Assert.DoesNotContain("no_parsed_data", wire);
        if (route == Vercel) Assert.Contains("simplyparse_parse", wire);
        Assert.Equal(new[] { SimplyUpload, SimplyDocument, SimplyDocument }, host.Requests.Select(request => request.Path));
    }

    [Theory]
    [InlineData("parser_not_found", HttpStatusCode.NotFound)]
    [InlineData("doc:invalid-input", HttpStatusCode.UnprocessableEntity)]
    [InlineData("insufficient_balance", HttpStatusCode.PaymentRequired)]
    public async Task SimplyParse_HTTP_200_errors_preserve_the_code_and_do_not_poll(string code, HttpStatusCode expected)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"status":"error","code":"{{{code}}}","message":"Native rejection {{{Key(Simply).Value}}}","data":null}
            """));
        using var response = await host.PostAsync(Chat, Document(Chat, "simplyparse/Configured-123").ToJsonString(), Key(Simply));
        Assert.Equal(expected, response.StatusCode);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("Native rejection", wire);
        Assert.Contains(code, wire);
        Assert.DoesNotContain(Key(Simply).Value, wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task SimplyParse_document_failure_is_terminal_and_does_not_return_entries()
    {
        await using var host = await Start(request => request.Path switch
        {
            SimplyUpload => FixtureHost.Json("""{"status":"success","data":{"document_id":"doc-1"}}"""),
            SimplyDocument => FixtureHost.Json("""
                {"status":"success","code":"document_retrieved","data":{"status":"failed","error":"File could not be decoded","entries":[]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Chat, Document(Chat, "simplyparse/Configured-123").ToJsonString(), Key(Simply));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("File could not be decoded", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count());
    }

    [Fact]
    public async Task Native_HTTP_errors_keep_the_status_diagnostic_and_retry_after_without_resubmitting()
    {
        await using var host = await Start(request => request.Host == "ocr.parser.company"
            ? Text(HttpStatusCode.TooManyRequests, "Wait before retrying", "7")
            : FixtureHost.Json("""{"error":{"code":"insufficient_credits","message":"Credits required"}}""", HttpStatusCode.PaymentRequired));
        using var parser = await host.PostAsync(Chat, Document(Chat, "theparsercompany/ocr").ToJsonString(), Key(Parser));
        Assert.Equal(HttpStatusCode.TooManyRequests, parser.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), parser.Headers.RetryAfter?.Delta);
        Assert.Contains("Wait before retrying", await parser.Content.ReadAsStringAsync());
        using var router = await host.PostAsync(Chat, Document(Chat, "ocrrouter/auto").ToJsonString(), Key(Router));
        Assert.Equal(HttpStatusCode.PaymentRequired, router.StatusCode);
        Assert.Contains("insufficient_credits", await router.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count());
    }

    [Theory]
    [InlineData("{\"job_id\":\"../other\"}", false)]
    [InlineData("{\"job_id\":\"parser-job\"}", true)]
    public async Task Parser_rejects_bad_job_references_and_does_not_fetch_results_for_failed_jobs(string submission, bool polls)
    {
        await using var host = await Start(request => request.Path == ParserUpload ? FixtureHost.Json(submission, HttpStatusCode.Accepted)
            : request.Path == ParserStatus ? FixtureHost.Json("""{"status":"failed","error":"Page processing failed"}""")
            : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync(Chat, Document(Chat, "theparsercompany/ocr").ToJsonString(), Key(Parser));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        if (polls) Assert.Contains("Page processing failed", await response.Content.ReadAsStringAsync());
        Assert.Equal(polls ? 2 : 1, host.Requests.Count());
    }

    [Fact]
    public async Task Polling_observes_request_cancellation_while_waiting_for_retry_after()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request => request.Path switch
        {
            SimplyUpload => FixtureHost.Json("""{"status":"success","data":{"document_id":"doc-1"}}"""),
            SimplyDocument => PollLimited(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat) { Content = JsonContent.Create(Document(Chat, "simplyparse/Configured-123")) };
        request.Headers.Add(Key(Simply).Name, Key(Simply).Value);
        var completion = host.Client.SendAsync(request, cancel.Token);
        await polled.Task.WaitAsync(cancel.Token);
        Assert.False(completion.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        Assert.Equal(2, host.Requests.Count());

        HttpResponseMessage PollLimited()
        {
            polled.TrySetResult();
            return Text(HttpStatusCode.TooManyRequests, "Try later", "60");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddOCRRouter().AddTheParserCompany().AddSimplyParse(),
            additionalHttpClients: [Router, Parser, Simply]);

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"{id}-fixture-secret");

    private static HttpResponseMessage Text(HttpStatusCode status, string message, string? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(message) };
        if (retryAfter is not null) response.Headers.Add("Retry-After", retryAfter);
        return response;
    }

    private static void Options(JsonObject body, string route, string provider, string options)
    {
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else body[provider] = JsonNode.Parse(options);
    }

    private static JsonObject Document(string route, string model, bool stream = false, bool linked = false)
    {
        var source = linked ? Url : Pdf;
        var anthropicSource = linked ? $$"""{"type":"url","url":"{{source}}"}"""
            : """{"type":"base64","media_type":"application/pdf","data":"AQID"}""";
        var streaming = stream ? "true" : "false";
        return JsonNode.Parse(route switch
        {
            Vercel => $$$"""{"model":"{{{model}}}","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","filename":"one.pdf","url":"{{{source}}}"}]}]}""",
            Responses => $$$"""{"model":"{{{model}}}","stream":{{{streaming}}},"input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","{{{(linked ? "file_url" : "file_data")}}}":"{{{source}}}"}]}]}""",
            Messages => $$$"""{"model":"{{{model}}}","stream":{{{streaming}}},"max_tokens":64,"messages":[{"role":"user","content":[{"type":"document","title":"one.pdf","source":{{{anthropicSource}}}}]}]}""",
            _ => $$$"""{"model":"{{{model}}}","stream":{{{streaming}}},"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{source}}}"}}]}]}"""
        })!.AsObject();
    }
}
