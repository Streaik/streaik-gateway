using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AxForgeExperientialLabsTests
{
    private static readonly (string, string) Ax = ("X-AxForge-Key", "ax_fixture");
    private static readonly (string, string) Xpl = ("X-ExperientialLabs-Key", "xpl_fixture");
    private const string AxHost = "api.axforge.ai", XplHost = "api.experientiallabs.ai";
    private const string AxCatalog = """
        {"object":"list","data":[{"id":"qwen3.8-27b","type":"chat","display_name":"Qwen3.8 27B","context_length":262144,"max_output_tokens":65536},
        {"id":"xev-latest","type":"decision"},{"id":"piper-ljspeech","type":"speech"},{"id":"ocr-eu","type":"ocr"}]}
        """;

    [Fact]
    public async Task Discovery_enriches_only_callable_ids_and_keeps_existing_pricing_shape()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (AxHost, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"qwen3.8-27b"},{"id":"xev-latest"},{"id":"piper-ljspeech"}]}"""),
            (AxHost, "/v1/public/models") => Public(request, AxCatalog),
            (XplHost, "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/version"},{"id":"veo","type":"video"},
                {"id":"explicit","type":"chat","name":"Explicit","input_nano_usd_per_million":4000000000,"output_nano_usd_per_million":20000000000}]}
                """),
            (XplHost, "/api/models?limit=100&offset=0") => Public(request, """
                {"models":[{"model":{"slug":"vendor/version","display_name":"Vendor","output_modalities":["text","image"],"context_window":1000},
                "providers":[{"input_nano_usd_per_million":4000000000,"output_nano_usd_per_million":20000000000}]}],"total":2}
                """),
            (XplHost, "/api/models?limit=100&offset=1") => Public(request, """
                {"models":[{"model":{"slug":"not-callable","output_modalities":["text"]}}],"total":2}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Ax, Xpl);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(rows, row => (string?)row!["id"] == id)!;
        Assert.Equal(65536, (int?)Model("axforge/qwen3.8-27b")["max_tokens"]);
        var axPrice = Model("axforge/qwen3.8-27b")["pricing"]!;
        Assert.NotNull(axPrice["input"]);
        Assert.Null(axPrice["currency"]);
        Assert.Null(axPrice["unit"]);
        Assert.Equal("decision", (string?)Model("axforge/xev-latest")["type"]);
        Assert.Equal("speech", (string?)Model("axforge/piper-ljspeech")["type"]);
        Assert.DoesNotContain(rows, row => (string?)row!["id"] is "axforge/ocr-eu" or "experientiallabs/not-callable");
        var variants = rows.Where(row => (string?)row!["id"] == "experientiallabs/vendor/version").ToArray();
        Assert.Equal(["image", "language"], variants.Select(row => (string)row!["type"]!).Order().ToArray());
        Assert.All(variants, row => Assert.Null(row!["pricing"]));
        Assert.Null(Model("experientiallabs/veo")["pricing"]);
        var price = Model("experientiallabs/explicit")["pricing"]!["input"]!.ToString();
        Assert.Equal(0.000004m, decimal.Parse(price, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture));
        Assert.All(host.Requests.Where(request => request.Path == "/v1/models" && request.Host is AxHost or XplHost), request =>
            Assert.Equal("Bearer " + (request.Host == AxHost ? Ax.Item2 : Xpl.Item2), request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Public_AxForge_listing_is_opt_in_and_does_not_call_ExperientialLabs_without_a_key()
    {
        await using var host = await Start(request => Public(request, AxCatalog), keylessAx: true);
        using var response = await host.GetAsync("/v1/models");
        Assert.Contains("axforge/ocr-eu", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, request => request.Host is AxHost or XplHost);
        Assert.Equal((AxHost, "/v1/public/models"), (sent.Host, sent.Path));
    }

    [Theory]
    [InlineData("axforge", "/v1/chat/completions", true)]
    [InlineData("axforge", "/v1/responses", false)]
    [InlineData("axforge", "/v1/messages", true)]
    [InlineData("experientiallabs", "/v1/chat/completions", false)]
    [InlineData("experientiallabs", "/v1/responses", true)]
    [InlineData("experientiallabs", "/v1/messages", false)]
    public async Task Text_protocols_preserve_native_options_and_use_the_correct_key(string provider, string path, bool streaming)
    {
        await using var host = await Start(request => request.Path == "/v1/models"
            ? FixtureHost.Json("""{"data":[{"id":"vendor/version","type":"chat","display_name":"Native"}]}""")
            : FixtureHost.Reply(request));
        var body = GatewayTests.Request(path, provider + "/vendor/version", streaming);
        body["future_option"] = new JsonArray(1, true);
        var key = provider == "axforge" ? Ax : Xpl;
        using var response = await host.PostAsync(path, body.ToJsonString(), key, ("anthropic-beta", "fixture-beta"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, request => request.Path == path);
        Assert.Equal("vendor/version", (string?)sent.Body!["model"]);
        Assert.Equal("[1,true]", sent.Body["future_option"]!.ToJsonString());
        if (key == Xpl && path == "/v1/messages")
        {
            Assert.Equal(key.Item2, sent.Headers["x-api-key"]);
            Assert.False(sent.Headers.ContainsKey("Authorization"));
        }
        else Assert.Equal("Bearer " + key.Item2, sent.Headers["Authorization"]);
        if (path == "/v1/messages") Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
    }

    [Fact]
    public async Task AxForge_OCR_edits_and_reranking_use_native_shapes()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/ocr" => FixtureHost.Json("""{"model":"ocr-eu","text":"Hello document","pages":[{"page":1,"agreement":0.9}],"usage":{"pages":1}}"""),
            "/v1/images/edits" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
            "/v1/rerank" => FixtureHost.Json("""{"results":[{"index":1,"relevance_score":0.9}],"usage":{"tokens":2}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var ocr = await host.PostAsync("/api/chat", """
            {"model":"axforge/ocr-eu","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","filename":"sample.pdf","url":"data:application/pdf;base64,AQID"}]}],
            "providerMetadata":{"axforge":{"lang":"nl"}}}
            """, Ax);
        var chat = await GatewayTests.Success(ocr);
        Assert.Contains("Hello document", chat);
        Assert.Contains("agreement", chat);
        using var image = await host.PostAsync("/v1/images/edits", """
            {"model":"axforge/flux2-klein-4b","prompt":"change the sky","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Ax);
        Assert.Contains("AQID", await GatewayTests.Success(image));
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"axforge/bge-reranker-v2-m3","query":"invoice","documents":{"type":"text","values":["other","invoice"]},"topN":1}
            """, Ax);
        Assert.Equal(1, (int?)(await Read(rank))["ranking"]![0]!["index"]);
        var document = Assert.Single(host.Requests, request => request.Path == "/v1/ocr").Body!;
        Assert.Equal("AQID", (string?)document["base64"]);
        Assert.Equal("sample.pdf", (string?)document["filename"]);
        Assert.Equal("nl", (string?)document["lang"]);
        var edit = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits").Body!;
        Assert.Equal("data:image/png;base64,AQID", (string?)edit["image"]);
        Assert.Null(edit["images"]);
        Assert.Equal(1, (int?)Assert.Single(host.Requests, request => request.Path == "/v1/rerank").Body!["top_n"]);
    }

    [Fact]
    public async Task AxForge_vision_OCR_uses_native_chat_completions()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"axforge/ovisocr3","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read this"},
            {"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}]}
            """, Ax);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, request => request.Host == AxHost);
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.Contains("data:image/png;base64,AQID", sent.Body!["messages"]!.ToJsonString());
    }

    [Theory]
    [InlineData("axforge", "xev-latest", "0.97", 0.97)]
    [InlineData("experientiallabs", "jev-latest", "\"true\"", 1)]
    public async Task SystemOne_handles_each_native_noul_type(string provider, string model, string noul, double probability)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/systemone", request.Path);
            Assert.Equal("evidence", (string?)request.Body!["state"]);
            Assert.Equal("noul", (string?)request.Body["questions"]!["flag"]!["type"]);
            return FixtureHost.Json($$$"""
                {"model":"{{{model}}}","answers":{"flag":{"type":"noul","noul":{{{noul}}}}},"usage":{"input_tokens":4,"output_tokens":0,"cost":0.000002}}
                """);
        });
        using var response = await host.PostAsync("/api/decisions", $$$$"""
            {"model":"{{{{provider}}}}/{{{{model}}}}","state":[{"type":"text","text":"evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Is it present?"}}}
            """, provider == "axforge" ? Ax : Xpl);
        var result = await Read(response);
        Assert.Equal(probability, (double?)result["answers"]!["flag"]!["probability"]);
        var cost = (decimal?)result["providerMetadata"]?["gateway"]?["cost"];
        Assert.Equal(provider == "axforge" ? 0.000000128m : 0.000002m, cost);
    }

    [Fact]
    public async Task ExperientialLabs_native_decisions_keep_cost_and_video_polls_without_resubmitting()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/decisions" => FixtureHost.Json("""
                {"model":"gpt-decisions","answers":[{"type":"predicate","name":"flag","probability":0.97}],"usage":{"input_tokens":96,"output_tokens":0,"cost":0.0000096,"is_byok":false},"provider":"openai"}
                """),
            "/v1/videos" => FixtureHost.Json("""{"model":"veo","id":"video_job1","status":"queued","progress":0}"""),
            "/v1/videos/video_job1" => FixtureHost.Json("""{"model":"veo","id":"video_job1","status":"completed","seconds":"8","size":"1280x720"}"""),
            "/v1/videos/video_job1/content" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var decision = await host.PostAsync("/v1/decisions", """
            {"model":"experientiallabs/gpt-decisions","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Is it present?"}]}
            """, Xpl);
        Assert.Equal(0.0000096m, (decimal?)(await Read(decision))["usage"]!["cost"]);
        using var start = await host.PostAsync("/api/videos", """
            {"model":"experientiallabs/veo","prompt":"a boat","duration":8,"resolution":"1280x720"}
            """, Xpl);
        var operation = (string)(await Read(start))["operation"]!;
        using var completed = await host.GetAsync("/api/videos/" + operation, Xpl);
        Assert.Contains("AQID", await GatewayTests.Success(completed));
        Assert.Equal("8", (string?)Assert.Single(host.Requests, request => request.Path == "/v1/videos").Body!["seconds"]);
        Assert.Single(host.Requests, request => request.Path == "/v1/videos/video_job1/content");
    }

    [Fact]
    public async Task ExperientialLabs_responses_forward_opaque_reasoning_in_inline_history()
    {
        await using var host = await Start(request => request.Path == "/v1/models"
            ? FixtureHost.Json("""{"data":[{"id":"vendor/version","type":"chat","display_name":"Native"}]}""")
            : FixtureHost.Reply(request));
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"experientiallabs/vendor/version","include":["reasoning.encrypted_content"],
            "input":[{"type":"reasoning","summary":[],"encrypted_content":"opaque-fixture"},{"role":"user","content":"Follow up"}]}
            """, Xpl);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/responses").Body!;
        Assert.Equal("opaque-fixture", (string?)sent["input"]![0]!["encrypted_content"]);
    }

    [Theory]
    [InlineData("axforge", "qwen3-embedding-0.6b")]
    [InlineData("experientiallabs", "vendor/embed")]
    public async Task Embeddings_preserve_token_batches_and_native_ids(string provider, string model)
    {
        await using var host = await Start(request => FixtureHost.Json("""
            {"object":"list","model":"embedding_fixture","data":[{"object":"embedding","embedding":[0.125],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2}}
            """));
        using var response = await host.PostAsync("/v1/embeddings", $$"""{"model":"{{provider}}/{{model}}","input":[[10,20]]}""",
            provider == "axforge" ? Ax : Xpl);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/embeddings").Body!;
        Assert.Equal(model, (string?)sent["model"]);
        Assert.Equal(20, (int?)sent["input"]![0]![1]);
    }

    [Fact]
    public async Task AxForge_audio_routes_use_multipart_and_keep_speech_alias()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => Binary("audio/wav"),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"fixture","native":{"marker":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"axforge/piper","input":"test"}""", Ax);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("audio/wav", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal("piper", (string?)Assert.Single(host.Requests, request => request.Path == "/v1/audio/speech").Body!["model"]);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("axforge/whisper-base"), "model");
        var sound = new ByteArrayContent([1, 2, 3]);
        sound.Headers.ContentType = new("audio/wav");
        form.Add(sound, "file", "test.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, Ax);
        Assert.Contains("fixture", await GatewayTests.Success(transcription));
        var upstream = Assert.Single(host.Requests, request => request.Path == "/v1/audio/transcriptions");
        Assert.StartsWith("multipart/form-data", upstream.ContentType);
        Assert.Contains("whisper-base", upstream.RawBody);
        Assert.DoesNotContain("axforge/whisper-base", upstream.RawBody);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, bool keylessAx = false)
        => FixtureHost.StartAsync(handler, configure: services => services.AddAxForge().AddExperientialLabs(),
            configureHost: builder => builder.Configuration["Providers:axforge:AllowKeylessModelListing"] = keylessAx.ToString(),
            additionalHttpClients: ["axforge", "experientiallabs", "axforge-assets", "experientiallabs-assets"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Public(FixtureHost.UpstreamRequest request, string json)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json(json);
    }

    private static HttpResponseMessage Binary(string type)
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new(HttpStatusCode.OK) { Content = content };
    }
}
