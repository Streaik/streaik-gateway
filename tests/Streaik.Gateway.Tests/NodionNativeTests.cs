using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Nodion;

namespace Streaik.Gateway.Tests;

public sealed class NodionNativeTests
{
    private static readonly (string Name, string Value) Key = ("X-Nodion-Key", "nodion_ai_fixture");
    private const string Token = """
        {"object":"list","data":[
          {"id":"vendor/Chat","kind":"chat","context_length":8192,"pricing":{"prompt":"0","completion":"0","input_cache_read":"0","input_cache_write":"0"}},
          {"id":"vendor/Vector","kind":"embeddings","pricing":{"prompt":"0.00000004"}},
          {"id":"vendor/Rank","kind":"rerank","pricing":{"prompt":"0.000002"}},
          {"id":"vendor/Decide","kind":"decision","pricing":{"prompt":"0.00000024"}}]}
        """;
    private const string Public = """
        {"data":[
          {"id":"vendor/Chat","kind":"chat","name":"Chat display name","is_ready":false,"supports_decisions":true,"max_output_length":256,
           "pricing":{"prompt":"0.000001","completion":"0.000002"}},
          {"id":"vendor/chat","kind":"chat","pricing":{"prompt":"0.00000008","completion":"0.00000033","input_cache_read":"0.000000021","input_cache_write":"0.00000008"}},
          {"id":"firecrawl/pdf-inspector","kind":"ocr","pricing":{"prompt":"0","completion":"0"},"pricing_page":{"page":"0.0002"}},
          {"id":"vendor/Hear","kind":"stt","pricing_audio":{"audio_second":"0.00005"}},
          {"id":"vendor/Socket","kind":"stt","supported_features":["realtime"]},
          {"id":"vendor/Say","kind":"tts","supports_voice_cloning":true,"voices":["en-US"],"pricing_character":{"character":"0.000016"}},
          {"id":"web-fetch","kind":"tool","pricing_unit":{"unit":"0.001"}}],"next_cursor":"page+2"}
        """;
    private const string PublicPage2 = """
        {"data":[{"id":"vendor/Paint","kind":"image","pricing_unit":{"unit":"0.012"}}],"next_cursor":null}
        """;

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Discovery_merges_catalogs_and_keeps_real_pricing_units(bool token, bool catalog)
    {
        await using var host = await Start(_ => throw new InvalidOperationException(), token, catalog);
        using var response = await host.GetAsync("/v1/models", Key);
        var models = (await Body(response))["data"]!.AsArray();
        var entries = models.ToDictionary(row => ((string)row!["id"]!, (string)row["type"]!), row => row!);
        var chat = entries[("nodion/vendor/Chat", "language")];
        Assert.Equal(token ? 0m : 0.000001m, (decimal?)chat["pricing"]!["input"]);
        if (token)
        {
            Assert.Equal(8192, (int?)chat["context_window"]);
            Assert.Equal(0m, (decimal?)chat["pricing"]!["input_cache_read"]);
            Assert.Equal(0m, (decimal?)chat["pricing"]!["input_cache_write"]);
            Assert.Equal(0m, (decimal?)entries[("nodion/vendor/Vector", "embedding")]["pricing"]!["output"]);
            Assert.Contains(("nodion/vendor/Rank", "reranking"), entries.Keys);
            Assert.Contains(("nodion/vendor/Decide", "decision"), entries.Keys);
        }
        if (catalog)
        {
            Assert.Equal("Chat display name", (string?)chat["name"]);
            Assert.Equal(256, (int?)chat["max_tokens"]);
            Assert.Equal(0m, (decimal?)entries[("nodion/vendor/Chat", "decision")]["pricing"]!["output"]);
            Assert.Equal(0.000000021m, (decimal?)entries[("nodion/vendor/chat", "language")]["pricing"]!["input_cache_read"]);
            foreach (var (id, type, rate) in new[] { ("firecrawl/pdf-inspector", "language", "$0.0002 per page"),
                ("vendor/Hear", "transcription", "$0.00005 per audio second"), ("vendor/Say", "speech", "$0.000016 per character"),
                ("vendor/Paint", "image", "$0.012 per image") })
            {
                var media = entries[("nodion/" + id, type)];
                Assert.Null(media["pricing"]);
                Assert.Contains(rate, (string?)media["description"]);
            }
        }
        Assert.DoesNotContain(entries.Keys, entry => entry.Item1 is "nodion/vendor/Socket" or "nodion/web-fetch");
        Assert.DoesNotContain("cloning", models.ToJsonString());
        Assert.Equal(catalog ? 3 : 2, host.Requests.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Responses_forward_stateless_history_and_native_tool_events(bool streaming, bool failed)
    {
        const string result = """
            {"id":"resp_fixture","object":"response","created_at":42,"model":"vendor/Chat","store":false,"status":"completed",
             "output":[{"type":"reasoning","id":"rs_fixture","summary":[],"content":[{"type":"reasoning_text","text":"native thought"}]},
                       {"type":"web_search_call","id":"ws_fixture","status":"completed","action":{"type":"search","query":"fixture","sources":[{"type":"url","url":"https://example.test/"}]}}],
             "usage":{"input_tokens":12,"output_tokens":3,"total_tokens":15,"provider":"fixture","providers":["fixture"],"cost":0.125,"currency":"EUR"}}
            """;
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/responses", call.Path);
            Assert.Equal(streaming, call.Stream);
            var request = call.Body!;
            Assert.Equal("vendor/Chat", (string?)request["model"]);
            Assert.Equal("all_turns", (string?)request["reasoning"]!["context"]);
            Assert.Equal("previous reasoning", (string?)request["input"]![0]!["content"]![0]!["text"]);
            Assert.Equal("nodion:web_news", (string?)request["tools"]![0]!["type"]);
            Assert.Equal(4, (int?)request["max_tool_calls"]);
            if (!streaming) return FixtureHost.Json(result);
            if (failed) return FixtureHost.Sse("""
                {"type":"response.failed","sequence_number":0,"response":{"id":"resp_fixture","model":"vendor/Chat","status":"failed","output":[],"error":{"code":"upstream_failed","message":"Route interrupted"}}}
                """);
            return FixtureHost.Sse("""
                {"type":"response.web_search_call.searching","sequence_number":0,"item_id":"ws_fixture","output_index":1}
                """, $$"""{"type":"response.completed","sequence_number":1,"response":{{JsonNode.Parse(result)!.ToJsonString()}}}""");
        });
        var request = JsonNode.Parse("""
            {"model":"nodion/vendor/Chat","input":[{"type":"reasoning","id":"rs_old","summary":[],"content":[{"type":"reasoning_text","text":"previous reasoning"}]},
              {"role":"user","content":"Next turn"}],"tools":[{"type":"nodion:web_news"}],"max_tool_calls":4,"reasoning":{"context":"all_turns"}}
            """)!;
        request["stream"] = streaming;
        using var response = await host.PostAsync("/v1/responses", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        if (failed)
        {
            Assert.Contains("response.failed", wire);
            Assert.Contains("Route interrupted", wire);
            Assert.DoesNotContain("currency", wire);
        }
        else
        {
            Assert.Contains("native thought", wire);
            Assert.Contains("https://example.test/", wire);
            Assert.Contains("\"currency\":\"EUR\"", wire);
            Assert.DoesNotContain("\"gateway\"", wire);
            if (streaming) Assert.Contains("response.web_search_call.searching", wire);
        }
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Embeddings_and_reranking_keep_provider_usage_and_native_extensions()
    {
        await using var host = await Start(call =>
        {
            if (call.Path == "/v1/embeddings")
            {
                Assert.Equal("vendor/Vector", (string?)call.Body!["model"]);
                Assert.Equal("two", (string?)call.Body["input"]![1]);
                return FixtureHost.Json("""
                    {"object":"list","model":"vendor/Vector","data":[{"index":0,"object":"embedding","embedding":[0.5]}],
                     "usage":{"prompt_tokens":8,"total_tokens":8,"cost":0.12,"currency":"USD","provider":"fixture"},"native_extension":true}
                    """);
            }
            Assert.Equal("/v1/rerank", call.Path);
            Assert.Equal("vendor/Rank", (string?)call.Body!["model"]);
            Assert.Equal("two", (string?)call.Body["documents"]![1]);
            Assert.Equal(1, (int?)call.Body["top_n"]);
            return FixtureHost.Json("""
                {"results":[{"index":1,"relevance_score":0.925}],"usage":{"prompt_tokens":10,"provider":"fixture","cost":0.03,"currency":"EUR"}}
                """);
        });
        using var native = await host.PostAsync("/v1/embeddings", """{"model":"nodion/vendor/Vector","input":["one","two"]}""", Key);
        var vector = await Body(native);
        Assert.True((bool?)vector["native_extension"]);
        Assert.Equal("USD", (string?)vector["usage"]!["currency"]);
        using var sdk = await host.PostAsync("/api/embeddings", """{"model":"nodion/vendor/Vector","values":["one","two"]}""", Key);
        var embedded = await Body(sdk);
        Assert.Equal("USD", (string?)embedded["response"]!["body"]!["usage"]!["currency"]);
        Assert.Null(embedded["providerMetadata"]?["gateway"]);
        using var rerank = await host.PostAsync("/api/rerank", """{"model":"nodion/vendor/Rank","query":"Which?","documents":{"type":"text","values":["one","two"]},"topN":1}""", Key);
        var ranking = await Body(rerank);
        Assert.Equal(1, (int?)ranking["ranking"]![0]!["index"]);
        Assert.Equal(0.925, (double?)ranking["ranking"]![0]!["relevanceScore"]);
        Assert.Equal("EUR", (string?)ranking["response"]!["body"]!["usage"]!["currency"]);
        Assert.Null(ranking["providerMetadata"]?["gateway"]);
    }

    [Theory]
    [InlineData("/api/decisions", "ticket severity")]
    [InlineData("/v1/decisions", "ticket severity")]
    public async Task Decisions_translate_System_One_questions_and_keep_native_legend(string route, string name)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/systemone", call.Path);
            Assert.Equal("vendor/Decide", (string?)call.Body!["model"]);
            var question = call.Body["questions"]!.AsObject().Single();
            Assert.Equal(name, question.Key);
            Assert.Equal("score", (string?)question.Value!["type"]);
            Assert.Equal("urgent", (string?)question.Value["criteria"]![1]);
            var reply = FixtureHost.Json($$$$"""
                {"model":"vendor/Decide","answers":{"{{{{name}}}}":{"type":"score","score":0.75,"confidence":0.6,
                 "legend":{"0":"low","1":"urgent"},"probabilities":{"0":0.25,"1":0.75}}},
                 "usage":{"input_tokens":31,"output_tokens":0,"provider":"fixture","cost":0.0007,"currency":"EUR"}}
                """);
            reply.Headers.Add("X-Request-ID", "req_decision");
            return reply;
        });
        var sdk = route.StartsWith("/api/");
        var body = sdk ? """
            {"model":"nodion/vendor/Decide","state":[{"type":"text","text":"Can’t pay"}],
             "questions":{"ticket severity":{"type":"score","criteria":["low","urgent"]}}}
            """ : """
            {"model":"nodion/vendor/Decide","input":"Can’t pay",
             "questions":[{"type":"score","name":"ticket severity","instructions":"How urgent?","levels":[{"label":"low"},{"label":"urgent"}]}]}
            """;
        using var response = await host.PostAsync(route, body, Key);
        var result = await Body(response);
        var score = sdk ? result["answers"]![name] : result["answers"]![0];
        Assert.Equal(0.75, (double?)score!["score"]);
        var raw = result["providerMetadata"]!["nodion"]!;
        Assert.Equal("urgent", (string?)raw["answers"]![name]!["legend"]!["1"]);
        Assert.Equal("EUR", (string?)raw["usage"]!["currency"]);
        Assert.Null(result["usage"]?["currency"]);
        Assert.Null(result["providerMetadata"]?["gateway"]);
        Assert.Equal("req_decision", sdk ? (string?)result["response"]!["id"] : Assert.Single(response.Headers.GetValues("X-Request-ID")));
    }

    [Fact]
    public async Task Decisions_preserve_Nodion_validation_diagnostics()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/systemone", call.Path);
            Assert.Equal("noul", (string?)call.Body!["questions"]!["looks-right"]!["type"]);
            return FixtureHost.Json("""{"detail":[{"loc":["body","questions","looks-right","criteria"],"msg":"Provide a criterion","type":"value_error"}]}""",
                HttpStatusCode.UnprocessableEntity);
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"nodion/vendor/Decide","state":[{"type":"text","text":"State"}],
             "questions":{"looks-right":{"type":"boolean","instructions":"Check state"}}}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("Provide a criterion", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/v1/chat/completions", "application/pdf", "document_url")]
    [InlineData("/v1/responses", "image/png", "image_url")]
    [InlineData("/api/chat", "application/pdf", "document_url")]
    [InlineData("/v1/messages", "application/pdf", "document_url")]
    public async Task Ocr_routes_attach_inline_data_and_retain_native_pages(string route, string mediaType, string field)
    {
        var data = $"data:{mediaType};base64,AQID";
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/ocr", call.Path);
            Assert.Equal("firecrawl/pdf-inspector", (string?)call.Body!["model"]);
            Assert.Equal(field, (string?)call.Body["document"]!["type"]);
            Assert.Equal(data, (string?)call.Body["document"]![field]);
            Assert.False(call.Stream);
            return FixtureHost.Json("""
                {"pages":[{"index":0,"markdown":"Extracted invoice","images":[],"blocks":[{"type":"table","table_html":"<table></table>","bbox":[0,1,2,3]}]}],
                 "usage_info":{"pages_processed":1},"native_extension":true}
                """);
        });
        var body = route switch
        {
            "/v1/chat/completions" => $$$"""{"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"scan.pdf","file_data":"{{{data}}}"}}]}]}""",
            "/v1/responses" => $$$"""{"input":[{"role":"user","content":[{"type":"input_image","image_url":"{{{data}}}"}]}],"stream":true}""",
            "/v1/messages" => """{"max_tokens":32,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}]}""",
            _ => $$$"""{"messages":[{"id":"u","role":"user","parts":[{"type":"file","url":"{{{data}}}","mediaType":"{{{mediaType}}}","filename":"scan.pdf"}]}]}"""
        };
        var request = JsonNode.Parse(body)!;
        request["model"] = "nodion/firecrawl/pdf-inspector";
        using var response = await host.PostAsync(route, request.ToJsonString(), Key, GatewayTests.AnthropicVersion);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Extracted invoice", result);
        Assert.Contains("pages_processed", result);
        Assert.Contains("table_html", result);
        Assert.DoesNotContain("prompt_tokens", result);
    }

    [Fact]
    public async Task Ocr_rejects_remote_attachments_without_an_upstream_post()
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"nodion/firecrawl/pdf-inspector","input":[{"role":"user","content":[{"type":"input_image","image_url":"https://example.test/scan.png"}]}]}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.All(host.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task Media_uses_multipart_binary_speech_and_inline_only_images()
    {
        await using var host = await Start(call =>
        {
            switch (call.Path)
            {
                case "/v1/audio/transcriptions":
                    Assert.StartsWith("multipart/form-data", call.ContentType);
                    Assert.Contains("vendor/Hear", call.RawBody);
                    Assert.Contains("clip.wav", call.RawBody);
                    Assert.Contains("abcdefgh", call.RawBody);
                    var transcriptReply = FixtureHost.Json("""{"text":"Transcribed clip","usage":{"duration":2.5},"future":"kept"}""");
                    transcriptReply.Headers.Add("X-Request-ID", "req_transcript");
                    return transcriptReply;
                case "/v1/audio/speech":
                    Assert.Equal("vendor/Say", (string?)call.Body!["model"]);
                    Assert.Equal("en-US", (string?)call.Body["voice"]);
                    Assert.Equal("Speak this", (string?)call.Body["input"]);
                    var speech = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                    speech.Content.Headers.ContentType = new("audio/mpeg");
                    speech.Headers.Add("X-Request-ID", "req_speech");
                    return speech;
                case "/v1/images/generations":
                    Assert.Equal("vendor/Paint", (string?)call.Body!["model"]);
                    Assert.Equal("b64_json", (string?)call.Body["response_format"]);
                    Assert.Equal("A red cube", (string?)call.Body["prompt"]);
                    return FixtureHost.Json("""{"created":1,"data":[{"b64_json":"iVBORw0KGgo="}],"output_format":"png"}""");
                default: throw new InvalidOperationException(call.Path);
            }
        });
        using var form = TranscriptionForm();
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        Assert.Equal("kept", (string?)(await Body(transcript))["future"]);
        Assert.Equal("req_transcript", Assert.Single(transcript.Headers.GetValues("X-Request-ID")));
        using var streamingForm = TranscriptionForm();
        streamingForm.Add(new StringContent("true"), "stream");
        using var rejectedStream = await host.PostFormAsync("/v1/audio/transcriptions", streamingForm, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectedStream.StatusCode);
        Assert.Single(host.Requests, r => r.Path == "/v1/audio/transcriptions");
        using var speechResult = await host.PostAsync("/v1/audio/speech", """{"model":"nodion/vendor/Say","input":"Speak this","voice":"en-US"}""", Key);
        await GatewayTests.Success(speechResult);
        Assert.Equal("audio/mpeg", speechResult.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speechResult.Content.ReadAsByteArrayAsync());
        Assert.Equal("req_speech", Assert.Single(speechResult.Headers.GetValues("X-Request-ID")));
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"nodion/vendor/Paint","prompt":"A red cube"}""", Key);
        Assert.Equal("iVBORw0KGgo=", (string?)(await Body(image))["data"]![0]!["b64_json"]);
        using var rejected = await host.PostAsync("/v1/images/generations", """{"model":"nodion/vendor/Paint","prompt":"A red cube","response_format":"url"}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Single(host.Requests, r => r.Path == "/v1/images/generations");
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"nodion/vendor/Paint","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"A red cube"}]}]}
            """, Key);
        var frames = await GatewayTests.Success(chat);
        Assert.Contains("iVBORw0KGgo=", frames);
        using var speechChat = await host.PostAsync("/api/chat", """
            {"model":"nodion/vendor/Say","providerMetadata":{"nodion":{"voice":"en-US"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Speak this"}]}]}
            """, Key);
        var speechFrames = await GatewayTests.Success(speechChat);
        Assert.Contains("synthesize_speech", speechFrames);
        Assert.Contains("\"mimeType\":\"audio/mpeg\",\"data\":\"AQID\"", speechFrames);
        using var transcriptionChat = await host.PostAsync("/api/chat", """
            {"model":"nodion/vendor/Hear","messages":[{"id":"u","role":"user","parts":[
             {"type":"file","filename":"clip.wav","mediaType":"audio/wav","url":"data:audio/wav;base64,YWJjZGVmZ2g="}]}]}
            """, Key);
        var transcriptFrames = await GatewayTests.Success(transcriptionChat);
        Assert.Contains("transcribe_audio", transcriptFrames);
        Assert.Contains("Transcribed clip", transcriptFrames);
    }

    private static MultipartFormDataContent TranscriptionForm()
    {
        var form = new MultipartFormDataContent { { new StringContent("nodion/vendor/Hear"), "model" } };
        var file = new ByteArrayContent("abcdefgh"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "clip.wav");
        return form;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> inference, bool token = true, bool catalog = true)
        => FixtureHost.StartAsync(call =>
        {
            if (call.Method == "GET")
            {
                Assert.DoesNotContain("Authorization", call.Headers.Keys);
                return (call.Host, call.Path) switch
                {
                    ("api.nodion.ai", "/v1/models") => token ? FixtureHost.Json(Token) : new(HttpStatusCode.ServiceUnavailable),
                    ("api.nodion.com", "/v2/public/ai/models") => catalog ? FixtureHost.Json(Public) : new(HttpStatusCode.ServiceUnavailable),
                    ("api.nodion.com", "/v2/public/ai/models?cursor=page%2B2") => FixtureHost.Json(PublicPage2),
                    _ => throw new InvalidOperationException(call.Path)
                };
            }
            Assert.Equal("api.nodion.ai", call.Host);
            Assert.Equal("Bearer " + Key.Value, call.Headers["Authorization"]);
            return inference(call);
        }, services => services.AddNodion(), additionalHttpClients: ["nodion"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
