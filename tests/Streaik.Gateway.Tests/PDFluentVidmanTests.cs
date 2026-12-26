using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.PDFluent;
using Streaik.Providers.VidmanAI;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class PDFluentVidmanTests
{
    private static readonly (string, string) PdfKey = ("X-PDFluent-Key", "pdf-fixture-secret");
    private static readonly (string, string) VidmanKey = ("X-VidmanAI-Key", "vidman-fixture-secret");
    private const string Chat = "/v1/chat/completions";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Pdfluent_extracts_inline_and_preserves_reported_credits(bool structured, bool useUs)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "api.pdfluent.com", structured ? "/v1/extract/schema" : "/v1/extract/markdown"),
                (request.Method, request.Host, request.Path));
            Assert.Equal(PdfKey.Item2, request.Headers["x-api-key"]);
            Assert.Equal(useUs ? "us" : null, request.Headers.GetValueOrDefault("PDFluent-Data-Region"));
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("one.pdf", request.RawBody);
            Assert.DoesNotContain("name=output", request.RawBody);
            if (structured)
            {
                Assert.Contains("name=options", request.RawBody);
                Assert.Contains("\"schema\":{\"type\":\"object\"}", request.RawBody);
                Assert.DoesNotContain("\"region\"", request.RawBody);
            }
            var response = structured ? Json("""{"subject":"Extracted"}""") : Text("# Extracted", "text/markdown");
            response.Headers.Add("x-pdfluent-credits", "9");
            response.Headers.Add("x-pdfluent-pages", "2");
            return response;
        });
        using var response = await host.PostAsync(Chat, Document("pdfluent/extract", structured
            ? "\"pdfluent\":{\"region\":\"us\",\"schema\":{\"type\":\"object\"}}," : ""), PdfKey);
        var result = await Body(response);
        var raw = result["providerMetadata"]!["pdfluent"]!["files"]![0]!["response"]!;
        Assert.Equal(9, (int)raw["x-pdfluent-credits"]!);
        Assert.Equal(2, (int)raw["x-pdfluent-pages"]!);
        Assert.Contains("Extracted", (string?)result["choices"]?[0]?["message"]?["content"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Pdfluent_does_not_retry_in_another_region_or_quality()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("us", request.Headers["PDFluent-Data-Region"]);
            Assert.Equal("/v1/extract/markdown", request.Path);
            return Json("""{"error":{"code":"quality_unavailable","message":"Tier unavailable"}}""", HttpStatusCode.NotImplemented);
        });
        using var response = await host.PostAsync(Chat, Document("pdfluent/extract", "\"pdfluent\":{\"region\":\"us\",\"quality\":\"auto\"},"), PdfKey);
        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains("quality_unavailable", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Vidman_document_and_rerank_preserve_native_usage()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(VidmanKey.Item2, request.Headers["x-api-key"]);
            if (request.Path == "/v1/documents")
            {
                Assert.Contains("name=field_schema", request.RawBody);
                Assert.Contains("\"type\":\"object\"", request.RawBody);
                return Json("""{"object":"document","fields":{"subject":"Extracted"},"pages":[{"page":1}],"usage":{"pages":1,"prompt_tokens":null,"credits":0.125}}""");
            }
            Assert.Equal("/v1/rerank", request.Path);
            Assert.Equal("vidman-rerank", (string?)request.Body?["model"]);
            Assert.Equal(1, (int?)request.Body?["top_n"]);
            Assert.False((bool?)request.Body?["return_documents"]);
            return Json("""{"object":"list","results":[{"index":1,"relevance_score":0.95}],"model":"vidman-rerank","usage":{"documents":2,"credits":0.75}}""");
        });
        using var doc = await host.PostAsync(Chat, Document("vidmanai/vidman-document",
            "\"vidmanai\":{\"task\":\"extract\",\"field_schema\":{\"type\":\"object\"}},"), VidmanKey);
        var raw = (await Body(doc))["providerMetadata"]!["vidmanai"]!["files"]![0]!["response"]!;
        Assert.Equal(0.125m, (decimal?)raw["usage"]?["credits"]);
        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"vidmanai/vidman-rerank","query":"example","documents":{"type":"text","values":["A","B"]},"topN":1,"providerOptions":{"vidmanai":{"return_documents":false}}}
            """, VidmanKey);
        var result = await Body(rerank);
        Assert.Equal(1, (int?)result["ranking"]?[0]?["index"]);
        Assert.Equal(2, (int?)result["providerMetadata"]?["vidmanai"]?["usage"]?["documents"]);
        Assert.Equal(0.75m, (decimal?)result["providerMetadata"]?["vidmanai"]?["usage"]?["credits"]);
    }

    [Fact]
    public async Task Vidman_broker_returns_only_the_existing_short_lived_credential_shape()
    {
        const string ticket = "fixture.single.use";
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "/v1/audio/realtime/sessions"), (request.Method, request.Path));
            Assert.Equal(VidmanKey.Item2, request.Headers["x-api-key"]);
            Assert.Equal("vendor/transcriber", (string?)request.Body?["model"]);
            Assert.Equal("mulaw", (string?)request.Body?["encoding"]);
            Assert.Equal(100, (int?)request.Body?["max_audio_seconds"]);
            Assert.Null(request.Body?["url"]);
            return Json($$$"""{"ticket":"{{{ticket}}}","url":"/v1/audio/realtime","session_id":"as_fixture","sample_rate":8000,"encoding":"mulaw","channels":1,"max_duration_seconds":100,"expires_at":"{{{DateTimeOffset.UtcNow.AddSeconds(55).ToString("O", CultureInfo.InvariantCulture)}}}"}""");
        });
        using var response = await host.PostAsync("/api/realtime/token/vidmanai/vendor/transcriber", """
            {"sessionConfig":{"providerOptions":{"vidmanai":{"encoding":"mulaw","max_audio_seconds":100,"url":"wss://untrusted.invalid"}}}}
            """, VidmanKey);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var payload = (await Body(response)).AsObject();
        Assert.Equal(ticket, (string?)payload["token"]);
        Assert.Equal("wss://api.vidman.ai/v1/audio/realtime", (string?)payload["url"]);
        Assert.Equal(3, payload.Count);
        Assert.DoesNotContain(VidmanKey.Item2, payload.ToJsonString());
    }

    [Fact]
    public async Task Vidman_catalog_paginates_without_extending_the_model_contract()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models?limit=100" => Json("""{"data":[{"id":"vendor/asr","type":"transcription","is_active":true,"supports_realtime":true,"pricing":{"currency":"INR","unit":"per_hour","input":{"min":30,"max":30}}}],"has_more":true,"last_id":"vendor/asr"}"""),
            "/v1/models?limit=100&after=vendor%2Fasr" => Json("""{"data":[{"id":"vendor/asr","type":"speech","is_active":true},{"id":"gone","type":"chat","is_active":false}]}"""),
            "/v1/audio/voices?limit=100" => Json("""{"data":[{"id":"vidman-meera","name":"Meera"}]}"""),
            "/v1/agents?limit=100" => Json("""{"data":[{"agent_id":"agt_example","is_active":true,"published_version":1,"name":"Example","config":{"private":"private-fixture"}}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", VidmanKey);
        var body = await Body(response);
        var rows = body["data"]!.AsArray().Where(row => ((string?)row?["id"])?.StartsWith("vidmanai/", StringComparison.Ordinal) == true).ToArray();
        var transcriber = Assert.Single(rows, row => (string?)row?["type"] == "transcription");
        Assert.Equal("realtime", (string?)transcriber?["tags"]?[0]);
        Assert.Null(transcriber?["pricing"]);
        Assert.Contains(rows, row => (string?)row?["id"] == "vidmanai/vendor/asr" && (string?)row?["type"] == "speech");
        Assert.Contains(rows, row => (string?)row?["id"] == "vidmanai/vidman-meera");
        Assert.Contains(rows, row => (string?)row?["id"] == "vidmanai/agt_example" && (string?)row?["tags"]?[0] == "agent");
        Assert.DoesNotContain("private-fixture", body.ToJsonString());
        Assert.All(rows, row => { Assert.Null(row?["realtimeProtocol"]); Assert.Null(row?["providerMetadata"]); });
    }

    [Fact]
    public async Task Vidman_agent_waits_for_cost_and_issues_a_caller_bound_receipt()
    {
        string? session = null;
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "/v1/runs/stream"), (request.Method, request.Path));
            Assert.Equal("agt_example", (string?)request.Body?["agent_id"]);
            var actual = (string?)request.Body?["session_id"];
            Assert.StartsWith("streaik_", actual);
            Assert.Equal(session ??= actual, actual);
            return Sse("""{"type":"token","run_id":"run_fixture","content":"Hello"}""",
                """{"type":"done","run_id":"run_fixture","output":"Hello","input_tokens":8,"output_tokens":2}""",
                """{"type":"cost","run_id":"run_fixture","credits":0.1825,"response_time_ms":200}""");
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"vidmanai/agt_example","input":"Hello"}""", VidmanKey);
        var body = await Body(response);
        Assert.Equal("completed", (string?)body["status"]);
        Assert.Equal("run_fixture", (string?)body["providerMetadata"]?["vidmanai"]?["run_id"]);
        Assert.Equal("INR", (string?)body["providerMetadata"]?["vidmanai"]?["currency"]);
        Assert.Equal(0.1825m, (decimal?)body["providerMetadata"]?["vidmanai"]?["cost"]?["credits"]);
        Assert.DoesNotContain(session!, body.ToJsonString());
        var receipt = Assert.Single(body["output"]!.AsArray(), item => (string?)item?["name"] == "vidman_session")!;
        var next = new JsonObject { ["model"] = "vidmanai/agt_example", ["input"] = new JsonArray(receipt.DeepClone(),
            new JsonObject { ["role"] = "user", ["content"] = "Next" }) };
        using var rejected = await host.PostAsync("/v1/responses", next.ToJsonString(), (VidmanKey.Item1, "different-caller"));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var accepted = await host.PostAsync("/v1/responses", next.ToJsonString(), VidmanKey);
        Assert.Equal("completed", (string?)(await Body(accepted))["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Vidman_interrupted_run_cancels_without_fabricating_usage()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/runs/stream" => Sse("""{"type":"token","run_id":"run_interrupted","content":"Partial"}"""),
            "/v1/runs/run_interrupted/cancel" when request.Method == "DELETE" => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"vidmanai/agt_example","input":"Hello"}""", VidmanKey);
        var body = await Body(response);
        Assert.Equal("incomplete", (string?)body["status"]);
        Assert.Null(body["providerMetadata"]?["vidmanai"]?["cost"]);
        Assert.Single(host.Requests, request => request.Method == "DELETE");
    }

    [Fact]
    public async Task Vidman_native_text_and_media_keep_provider_extensions_and_optional_voice()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(VidmanKey.Item2, request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return request.Path switch
            {
                "/v1/models?limit=100" => Json("""{"data":[{"id":"vendor/chat","type":"chat","is_active":true}]}"""),
                Chat when (string?)request.Body?["conversation_id"] == "conv_fixture" => Json("""
                    {"id":"chatcmpl-fixture","object":"chat.completion","model":"vendor/chat","created":1710000000,"choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}],"conversation_id":"conv_fixture","usage":{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10,"credits":0.125}}
                    """),
                "/v1/messages" when request.Headers.GetValueOrDefault("anthropic-version") == "2023-06-01" => Sse(
                    """{"type":"message_start","message":{"id":"msg_1","type":"message","model":"vendor/chat","role":"assistant","content":[],"usage":{"input_tokens":8,"output_tokens":0}}}""",
                    """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3,"credits":0.25}}""",
                    """{"type":"message_stop"}"""),
                "/v1/embeddings" => Json("""{"object":"list","model":"vidman-embed","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":1,"total_tokens":1,"credits":0.5}}"""),
                "/v1/audio/speech" when request.Body?["voice"] is null => Text("sample audio", "audio/mpeg"),
                "/v1/audio/transcriptions" when request.RawBody?.Contains("sample.wav", StringComparison.Ordinal) == true =>
                    Json("""{"text":"sample transcript","usage":{"audio_seconds":0.5,"credits":0.02}}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var chat = await host.PostAsync(Chat,
            """{"model":"vidmanai/vendor/chat","messages":[{"role":"user","content":"Hi"}],"providerOptions":{"vidmanai":{"conversation_id":"conv_fixture"}}}""", VidmanKey);
        var chatResult = await Body(chat);
        Assert.Equal("conv_fixture", (string?)chatResult["conversation_id"]);
        Assert.Equal(0.125m, (decimal?)chatResult["usage"]?["credits"]);
        using var messages = await host.PostAsync("/v1/messages",
            """{"model":"vidmanai/vendor/chat","max_tokens":32,"stream":true,"messages":[{"role":"user","content":"Hi"}]}""", VidmanKey,
            ("anthropic-version", "2023-06-01"));
        Assert.Contains("\"credits\":0.25", await GatewayTests.Success(messages));
        using var embed = await host.PostAsync("/v1/embeddings", """{"model":"vidmanai/vidman-embed","input":"Hello"}""", VidmanKey);
        Assert.Equal(0.5m, (decimal?)(await Body(embed))["usage"]?["credits"]);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"vidmanai/vendor/tts","input":"Hello"}""", VidmanKey);
        Assert.Equal("sample audio", await GatewayTests.Success(speech));
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = new MultipartFormDataContent
        {
            { new StringContent("vidmanai/vidman-transcribe"), "model" },
            { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "sample.wav" }
        } };
        upload.Headers.Add(VidmanKey.Item1, VidmanKey.Item2);
        using var transcription = await host.Client.SendAsync(upload);
        Assert.Equal(0.02m, (decimal?)(await Body(transcription))["usage"]?["credits"]);
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond)
        => StartAsync(respond, services => services.AddPDFluent().AddVidmanAI().AddStreaikReferences(),
            additionalHttpClients: ["pdfluent", "vidmanai"]);

    private static HttpResponseMessage Text(string body, string contentType)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static string Document(string model, string options) => $$$"""
        {"model":"{{{model}}}",{{{options}}}"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"data:application/pdf;base64,AQID"}}]}]}
        """;
}
