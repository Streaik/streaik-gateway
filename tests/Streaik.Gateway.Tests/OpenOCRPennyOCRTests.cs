using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.OpenOCR;
using Streaik.Providers.PennyOCR;

namespace Streaik.Gateway.Tests;

public sealed class OpenOCRPennyOCRTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string OpenModel = "openocr/vendor/engine", PennyModel = "pennyocr/pennyocr-text";
    private const string Pdf = "data:application/pdf;base64,AQID", Url = "https://example.test/one.pdf?secret=signed-fixture";
    private static readonly (string, string) Open = ("X-Openocr-Key", "openocr-fixture-key");
    private static readonly (string, string) Penny = ("X-Pennyocr-Key", "pennyocr-fixture-key");

    [Fact]
    public async Task Models_use_public_engine_ids_and_documented_PennyOCR_ids()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(("GET", "api.open-ocr.com", "/v1/engines"), (call.Method, call.Host, call.Path));
            Assert.False(call.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""
                {"data":[{"id":"vendor/engine","canonical_model_id":"group","name":"PDF Engine","status":"available"},
                  {"id":"next","status":"coming_soon"},{"id":"batch","status":"available","batch_only":true}]}
                """);
        });
        using var response = await host.GetAsync("/v1/models", Open, Penny);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("PDF Engine", (string?)models[OpenModel]!["name"]);
        Assert.Equal("language", (string?)models[PennyModel]!["type"]);
        Assert.Contains("pennyocr/pennyocr-markdown", models.Keys);
        Assert.DoesNotContain("openocr/group", models.Keys);
        Assert.DoesNotContain("openocr/batch", models.Keys);
        Assert.DoesNotContain("openocr/next", models.Keys);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task OpenOCR_preserves_raw_options_and_early_flushed_partial_result(string route, bool stream)
    {
        const string uuid = "171ce39c-f976-4844-89ba-5fa25225f75f";
        await using var host = await Start(call =>
        {
            Assert.Equal(("POST", "api.open-ocr.com", "/v1/ocr"), (call.Method, call.Host, call.Path));
            Assert.Equal("Bearer " + Open.Item2, call.Headers["Authorization"]);
            Assert.Equal(uuid, call.Headers["Idempotency-Key"]);
            Assert.Equal("vendor/engine", (string?)call.Body!["engine"]);
            Assert.Equal("AQID", (string?)call.Body["input"]!["data_base64"]);
            Assert.Equal("application/pdf", (string?)call.Body["input"]!["mime_type"]);
            Assert.Equal("[false,null]", call.Body["native_settings"]!["extra"]!.ToJsonString());
            Assert.False(call.Body.AsObject().ContainsKey("fallback"));
            return FixtureHost.Json("""
                 {"request_id":"req_fixture","status":"partial","http_status":200,"extracted_text":"# Scanned text",
                  "warning":"A page was skipped","cost_debited":0.0025,"metadata":{"counter":9007199254740993},"authorization":"openocr-fixture-key"}
                """, HttpStatusCode.Accepted);
        });
        var body = Document(route, OpenModel, stream);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""
            {"openocr":{"engine":"ignored","input":{"type":"url"},"native_settings":{"extra":[false,null]}}}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), Open, ("Idempotency-Key", uuid));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Scanned text", wire);
        Assert.Contains("req_fixture", wire);
        Assert.Contains("A page was skipped", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain(Open.Item2, wire);
        if (route == Vercel)
        {
            Assert.Contains("openocr_ocr", wire);
            Assert.Contains("providerExecuted", wire);
            Assert.Contains("structuredContent", wire);
        }
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OpenOCR_follows_provider_job_status_and_result_without_resubmitting()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("Bearer " + Open.Item2, call.Headers["Authorization"]);
            return call.Path switch
            {
                "/v1/ocr" => FixtureHost.Json("""
                    {"status":"processing","poll_url":"/v1/ocr/jobs/job_1/status","request_id":"req_1"}
                    """, HttpStatusCode.Accepted),
                "/v1/ocr/jobs/job_1/status" => FixtureHost.Json("""{"job_id":"job_1","status":"succeeded"}"""),
                "/v1/ocr/jobs/job_1/result" => FixtureHost.Json("""{"job_id":"job_1","status":"succeeded","extracted_text":"job output"}"""),
                _ => throw new InvalidOperationException(call.Path)
            };
        });
        var body = Document(Responses, OpenModel, remote: true);
        body["openocr"] = JsonNode.Parse("""{"mode":"async","fallback":"similar"}""");
        using var response = await host.PostAsync(Responses, body.ToJsonString(), Open);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("job output", wire);
        Assert.Contains("req_1", wire);
        Assert.Collection(host.Requests, post =>
        {
            Assert.Equal("POST", post.Method);
            Assert.True(Guid.TryParseExact(post.Headers["Idempotency-Key"], "D", out _));
            Assert.Equal(Url, (string?)post.Body!["input"]!["url"]);
            Assert.Equal("async", (string?)post.Body["mode"]);
            Assert.Equal("similar", (string?)post.Body["fallback"]);
        }, status => Assert.Equal("GET", status.Method), result => Assert.Equal("GET", result.Method));
    }

    [Theory]
    [InlineData("""{"status":"processing","poll_url":"https://example.test/v1/ocr/req_1"}""", HttpStatusCode.BadGateway)]
    [InlineData("""{"status":"timeout","http_status":503,"retry_after_seconds":30}""", HttpStatusCode.ServiceUnavailable)]
    [InlineData("""{"status":"error","http_status":422,"error":{"message":"Invalid native option"}}""", HttpStatusCode.UnprocessableEntity)]
    public async Task OpenOCR_does_not_poll_terminal_errors_or_forward_credentials_to_foreign_poll_urls(string payload, HttpStatusCode status)
    {
        await using var host = await Start(_ => FixtureHost.Json(payload, HttpStatusCode.Accepted));
        using var response = await host.PostAsync(Chat, Document(Chat, OpenModel).ToJsonString(), Open);
        Assert.Equal(status, response.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OpenOCR_accepts_image_input_and_keeps_native_markdown_and_warning_headers()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("image/png", (string?)call.Body!["input"]!["mime_type"]);
            Assert.Equal("markdown", (string?)call.Body["output_format"]);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("# heading\n\n", Encoding.UTF8, "text/markdown") };
            result.Headers.Add("x-ocr-warning", "Output is incomplete");
            result.Headers.Add("x-ocr-pages", "1");
            return result;
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"openocr/vendor/engine","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}],
             "openocr":{"output_format":"markdown"}}
            """, Open);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("# heading\n\n", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal("Output is incomplete", (string?)result["providerMetadata"]!["openocr"]!["files"]![0]!["headers"]!["x-ocr-warning"]);
    }

    [Theory]
    [InlineData(Chat, true, false)]
    [InlineData(Responses, false, false)]
    [InlineData(Messages, true, true)]
    [InlineData(Vercel, true, true)]
    public async Task PennyOCR_uses_native_document_transport_and_preserves_page_results(string route, bool stream, bool remote)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("api.pennyocr.com", call.Host);
            Assert.Equal("Bearer " + Penny.Item2, call.Headers["Authorization"]);
            if (remote)
            {
                Assert.Equal("/v1/ocr/url", call.Path);
                Assert.Equal(Url, (string?)call.Body!["url"]);
                Assert.Equal("text", (string?)call.Body["format"]);
                Assert.Equal("1-2,4", (string?)call.Body["pages"]);
                Assert.Equal(0.01m, (decimal?)call.Body["max_cost_usd"]);
            }
            else
            {
                Assert.Equal("/v1/ocr?format=text", call.Path);
                Assert.StartsWith("multipart/form-data;", call.ContentType);
                Assert.Contains("name=file", call.RawBody);
                Assert.Contains("filename=one.pdf", call.RawBody);
                Assert.Contains("Content-Type: application/pdf", call.RawBody);
            }
            return FixtureHost.Json($$"""
                {"id":"ocr_fixture","model":"nuextract3","pages":2,"text":"page one\fpage two","cost_usd":0.0015,
                 "page_results":[{"page":1,"text":"page one","future":[null,9]}],"echoed_url":{{System.Text.Json.JsonSerializer.Serialize(Url)}}}
                """);
        });
        var body = Document(route, PennyModel, stream, remote);
        if (remote) body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""
            {"pennyocr":{"pages":"1-2,4","max_cost_usd":0.01,"url":"https://override.invalid"}}
            """);
        if (route == Vercel) body["messages"]!.AsArray().Insert(0, JsonNode.Parse("""
            {"id":"previous","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"pennyocr_ocr",
              "toolCallId":"pennyocr-ocr-previous","state":"output-available","providerExecuted":true,"input":{},"output":{},
              "toolMetadata":{"streaikHosted":true}}]}
            """));
        using var response = await host.PostAsync(route, body.ToJsonString(), Penny);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("page one", wire);
        Assert.Contains("page two", wire);
        Assert.Contains("page_results", wire);
        Assert.Contains("0.0015", wire);
        if (remote) Assert.DoesNotContain("signed-fixture", wire);
        if (route == Vercel) Assert.Contains("pennyocr_ocr", wire);
        Assert.Single(host.Requests);
    }

    private static JsonObject Document(string route, string model, bool stream = false, bool remote = false)
    {
        var value = remote ? Url : Pdf;
        var (field, source) = remote ? ("file_url", "url") : ("file_data", "base64");
        var attachment = remote ? $$"""{"type":"{{source}}","url":"{{value}}"}"""
            : """{"type":"base64","media_type":"application/pdf","data":"AQID"}""";
        var body = JsonNode.Parse(route switch
        {
            Chat => $$$"""{"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{value}}}"}}]}]}""",
            Responses => $$"""{"input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","{{field}}":"{{value}}"}]}]}""",
            Messages => $$"""{"max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","title":"one.pdf","source":{{attachment}}}]}]}""",
            _ => $$"""{"messages":[{"id":"latest","role":"user","parts":[{"type":"file","filename":"one.pdf","mediaType":"application/pdf","url":"{{value}}"}]}]}"""
        })!.AsObject();
        body["model"] = model;
        if (route != Vercel) body["stream"] = stream;
        return body;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddOpenOCR().AddPennyOCR(), additionalHttpClients: ["openocr", "pennyocr"]);
}
