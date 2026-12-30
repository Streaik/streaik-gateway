using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class TranscrevoLearnyaNeuroBlockTests
{
    private static readonly (string, string) Tr = ("X-Transcrevo-Key", "tk_test");
    private static readonly (string, string) Ly = ("X-Learnya-Key", "lya_test");
    private static readonly (string, string) Nb = ("X-NeuroBlock-Key", "nb_test");
    private const string Recording = """{"model":"transcrevo/trv-1","audio":"AQID","mediaType":"audio/wav"}""";
    private const string Processing = """{"data":{"id":"job","status":"processing","cost":0}}""";
    private const string Poll = "/v1/transcripts/job?wait=30";

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => StartAsync(respond,
        configure: services => services.AddTranscrevo().AddLearnya().AddNeuroBlock(),
        additionalHttpClients: ["transcrevo", "learnya", "learnya-assets", "neuroblock"]);
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_separates_chat_agents_and_voices_and_never_advertises_realtime()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.learnya.ai", "/v1/models") => Json("""{"data":[{"id":"flash","created":0,"default":true}]}"""),
            ("api.learnya.ai", "/v1/assistants/models") => Json("""{"data":[{"id":"flash"},{"id":"../bad"}]}"""),
            ("api.learnya.ai", "/v1/audio/capabilities") => Json("""{"speech":true,"transcription":true,"translation":{"available":true}}"""),
            ("api.learnya.ai", "/v1/audio/voices") => Json("""{"data":[{"id":"fr-claire","label":"Claire","credit":"Artist"},{"id":"fr-claire"}]}"""),
            ("api.neuroblockos.com", "/v1/models") => Json("""{"data":[{"id":"neuroai-9b"},{"id":"custom-id"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unkeyed);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Tr, Ly, Nb);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal("transcription", (string?)models["transcrevo/trv-1"]!["type"]);
        Assert.Equal("language", (string?)models["learnya/flash"]!["type"]);
        Assert.Equal("agent", (string?)models["learnya/agent/flash"]!["tags"]![0]);
        Assert.Equal("voice", (string?)models["learnya/speech/fr-claire"]!["tags"]![0]);
        Assert.Equal("translate", (string?)models["learnya/transcription/translate"]!["tags"]![0]);
        Assert.Equal("image", (string?)models["learnya/image"]!["type"]);
        Assert.Equal("embedding", (string?)models["learnya/learnya-embed"]!["type"]);
        Assert.Equal("language", (string?)models["neuroblock/custom-id"]!["type"]);
        Assert.Equal("language", (string?)models["neuroblock/extract-document"]!["type"]);
        Assert.Contains("neuroblock/neuroai-9b", models.Keys);
        Assert.DoesNotContain("neuroblock/neuroai-27b", models.Keys);
        Assert.DoesNotContain(models.Keys, k => k.Contains(".."));
        Assert.All(models.Values, m => Assert.DoesNotContain("realtime", m!.ToJsonString()));
        Assert.All(host.Requests, r => Assert.Equal(r.Host == "api.learnya.ai" ? "Bearer lya_test" : "Bearer nb_test", r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Transcrevo_retries_only_creation_then_captures_decimal_timings_speakers_and_actual_charge_before_deleting()
    {
        int creates = 0, polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/v1/uploads" => Json("""{"data":{"id":"first-upload"}}"""),
            "/v1/transcripts" when ++creates == 1 => Json("{}", HttpStatusCode.BadGateway),
            "/v1/transcripts" => Json(Processing, HttpStatusCode.Created),
            Poll when ++polls == 1 => Json(Processing),
            Poll => Json("""
                {"data":{"id":"job","status":"done","text":"Bonjour","language":"fr","durationSeconds":1.7,"cost":1.125,
                "words":[{"text":"Bonjour","start":0.125,"end":1.25,"speaker":"A"}],
                "utterances":[{"text":"Bonjour","start":0.1,"end":1.5,"speaker":"A","overlap":true}],
                "diarizationSegments":[{"start":0.1,"end":1.5,"speakers":["A","B"]}]}}
                """),
            "/v1/transcripts/job" when r.Method == "DELETE" => Json("{}"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"transcrevo/trv-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"transcrevo":{
            "language":"fr","speakers":"2-5","glossary":{"a":"A"},"uploadId":"other","url":"https://invalid.example"}}}
            """, Tr);
        var result = await Read(response);
        Assert.Equal(0.125, (double?)result["words"]![0]!["startSecond"]);
        Assert.Equal(1.5, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Equal(1.7, (double?)result["durationInSeconds"]);
        var meta = result["providerMetadata"]!;
        Assert.Equal(0.01125m, (decimal?)meta["gateway"]!["cost"]);
        Assert.True((bool?)meta["transcrevo"]!["utterances"]![0]!["overlap"]);
        Assert.Equal("B", (string?)meta["transcrevo"]!["diarizationSegments"]![0]!["speakers"]![1]);
        Assert.Equal(1.125m, (decimal?)result["usage"]!["cost"]);
        var sent = host.Requests.ToArray();
        Assert.Equal(["/v1/uploads", "/v1/transcripts", "/v1/transcripts", Poll, Poll, "/v1/transcripts/job"], sent.Select(r => r.Path));
        Assert.Equal("application/octet-stream", sent[0].ContentType);
        Assert.Equal("\u0001\u0002\u0003", sent[0].RawBody);
        Assert.Equal("first-upload", sent[1].Headers["Idempotency-Key"]);
        Assert.Equal("first-upload", sent[2].Headers["Idempotency-Key"]);
        Assert.Equal(sent[1].RawBody, sent[2].RawBody);
        Assert.Equal("first-upload", (string?)sent[1].Body!["uploadId"]);
        Assert.Equal("2-5", (string?)sent[1].Body!["speakers"]);
        Assert.Null(sent[1].Body!["url"]);
        Assert.Equal("DELETE", sent[^1].Method);
        Assert.All(sent, r => Assert.Equal("Bearer tk_test", r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Reuse_is_rejected_before_upload_and_200_results_are_never_deleted_or_estimated()
    {
        await using var host = await Start(r => r.Path == "/v1/uploads" ? Json("""{"data":{"id":"up"}}""")
            : Json("""{"data":{"id":"existing","status":"done","text":"hello","durationSeconds":800}}"""));
        using var rejected = await host.PostAsync("/api/transcriptions", """
            {"model":"transcrevo/trv-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"transcrevo":{"reuseIfIdentical":true}}}
            """, Tr);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync("/api/transcriptions", Recording, Tr);
        Assert.Null((await Read(response))["providerMetadata"]!["gateway"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Disconnect_interrupts_retry_after_and_cleanup_survives_the_canceled_token()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/uploads") return Json("""{"data":{"id":"up"}}""");
            if (r.Path == "/v1/transcripts") return Json(Processing, HttpStatusCode.Created);
            if (r.Path == Poll)
            {
                var response = Json(Processing);
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(1));
                polling.TrySetResult();
                return response;
            }
            if (r.Path == "/v1/transcripts/job/cancel") return Json(Processing.Replace("processing", "canceled"));
            if (r.Method == "DELETE") deleted.TrySetResult();
            return Json("{}");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transcriptions")
            { Content = new StringContent(Recording, Encoding.UTF8, "application/json") };
        request.Headers.Add(Tr.Item1, Tr.Item2);
        using var caller = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, caller.Token);
        await polling.Task.WaitAsync(TimeSpan.FromSeconds(10));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Poll, "/v1/transcripts/job/cancel", "/v1/transcripts/job"], host.Requests.Skip(2).Select(r => r.Path));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("processing")]
    public async Task Only_unfinished_jobs_are_canceled_and_polling_is_bounded(string status)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/uploads" => Json("""{"data":{"id":"up"}}"""),
            "/v1/transcripts" => Json(Processing, HttpStatusCode.Created),
            Poll => Json(Processing.Replace("processing", status)),
            "/v1/transcripts/job/cancel" => Json(Processing.Replace("processing", "canceled")),
            _ => Json("{}")
        });
        using var response = await host.PostAsync("/api/transcriptions", Recording, Tr);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(status == "processing" ? 120 : 1, host.Requests.Count(r => r.Path == Poll));
        Assert.Equal(status == "processing" ? 1 : 0, host.Requests.Count(r => r.Path.EndsWith("/cancel")));
        Assert.Equal("DELETE", host.Requests.Last().Method);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Learnya_agent_always_uses_stateless_SSE_and_preserves_history_and_usage(bool stream)
    {
        await using var host = await Start(_ => Sse(
            """{"id":"run","model":"a1","choices":[{"index":0,"delta":{"content":"hello"}}]}""",
            """{"id":"run","model":"a1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"learnya":{"runStatus":"completed"}}""",
            """{"id":"run","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":1,"total_tokens":9}}""", "[DONE]"));
        using var response = await host.PostAsync("/v1/chat/completions", $$$$"""
            {"model":"learnya/agent/a1","stream":{{{{(stream ? "true" : "false")}}}},"messages":[{"role":"system","content":"policy"},
            {"role":"assistant","content":"before"},{"role":"user","content":"again"}],"providerOptions":{"learnya":{"threadId":"old","store":true,"streamTransport":"ws"}}}
            """, Ly);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("\"total_tokens\":9", output);
        var call = Assert.Single(host.Requests);
        Assert.True(call.Stream);
        Assert.Equal("/v1/agents/a1/chat/completions", call.Path);
        Assert.Equal(3, call.Body!["messages"]!.AsArray().Count);
        Assert.False((bool?)call.Body["store"]);
        Assert.Null(call.Body["threadId"]);
        Assert.Equal("sse", (string?)call.Body["streamTransport"]);
        Assert.True((bool?)call.Body["stream_options"]!["include_usage"]);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("withheld")]
    public async Task Learnya_never_returns_false_agent_success(string status)
    {
        await using var host = await Start(_ => status == "withheld"
            ? new(HttpStatusCode.OK) { Content = new StringContent("event: withheld\ndata: {}\n\n", Encoding.UTF8, "text/event-stream") }
            : Sse($$$"""{"choices":[{"delta":{},"finish_reason":"stop"}],"learnya":{"runStatus":"{{{status}}}"}}""", "[DONE]"));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"learnya/agent/auto","messages":[{"role":"user","content":"go"}]}""", Ly);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Learnya_media_uses_plan_defaults_and_translation_preserves_both_languages()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/images/generations" => Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
            "/v1/audio/speech" => Wave(),
            "/v1/audio/translations" => Json("""{"text":"hallo","language":"nl","segments":[{"start":0.2,"end":1.1,"text":"hallo"}]}"""),
            "/v1/audio/transcriptions" => Json("""{"text":"hi","learnya_cut":"token_bound","words":[{"word":"hi","start":0.4,"end":0.8}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"learnya/image","prompt":"snow"}""", Ly);
        Assert.Contains("AQID", await GatewayTests.Success(image));
        using var speech = await host.PostAsync("/api/chat", """
            {"model":"learnya/speech/fr-claire","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"salut"}]}]}
            """, Ly);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        Assert.Equal("fr-claire", (string?)host.Requests.Last().Body!["voice"]);
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"learnya/transcription","audio":"AQID","mediaType":"audio/wav"}""", Ly);
        var data = await Read(transcript);
        Assert.Equal(0.4, (double?)data["words"]![0]!["startSecond"]);
        Assert.Equal("token_bound", (string?)data["providerMetadata"]!["learnya"]!["learnya_cut"]);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2]), "file", "test.mp3");
        form.Add(new StringContent("learnya/transcription/translate"), "model");
        form.Add(new StringContent("fr"), "language");
        form.Add(new StringContent("nl"), "target_language");
        using var translated = await host.PostFormAsync("/v1/audio/transcriptions", form, Ly);
        Assert.Equal("hallo", (string?)(await Read(translated))["text"]);
        var upload = Assert.Single(host.Requests, r => r.Path == "/v1/audio/translations").RawBody!;
        Assert.Contains("\r\n\r\nfr\r\n", upload);
        Assert.Contains("\r\n\r\nnl\r\n", upload);
        Assert.All(host.Requests, r => { Assert.Null(r.Body?["model"]); Assert.DoesNotContain("name=model", r.RawBody!); });
    }

    [Theory]
    [InlineData("learnya", "flash", "learnya-embed")]
    [InlineData("neuroblock", "custom", "bge-m3")]
    public async Task Compatible_chat_and_embeddings_are_scoped_and_unpriced(string provider, string model, string embed)
    {
        var key = provider == "learnya" ? Ly : Nb;
        await using var host = await Start(r => r.Path == "/v1/embeddings" ? Json("""
            {"data":[{"object":"embedding","index":0,"embedding":[1,0]}],"usage":{"prompt_tokens":4,"total_tokens":4}}
            """) : Reply(r));
        using var chat = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"{{provider}}/{{model}}","stream":true,"messages":[{"role":"user","content":"hi"}]}
            """, key);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        var plain = Assert.Single(host.Requests).Body!;
        Assert.Equal(model, (string?)plain["model"]);
        Assert.Null(plain["allowed_tools"]);
        using var embedding = await host.PostAsync("/v1/embeddings", $$"""{"model":"{{provider}}/{{embed}}","input":["Hello"]}""", key);
        var vectors = await Read(embedding);
        Assert.Equal(4, (int?)vectors["usage"]!["total_tokens"]);
        Assert.Null(vectors["providerMetadata"]?["gateway"]);
        Assert.Equal(embed, (string?)host.Requests.Last().Body!["model"]);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + key.Item2, r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Chat_compatibility_routes_images_documents_and_transcripts_without_calling_a_chat_model()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/images/generations" => Json("""{"data":[{"b64_json":"AQID"}]}"""),
            "/api/v1/external/extract-document" => Json("""{"text":"scan","ocr_method":"nova_ocr_image"}"""),
            "/v1/uploads" => Json("""{"data":{"id":"up"}}"""),
            "/v1/transcripts" => Json(Processing, HttpStatusCode.Created),
            Poll => Json("""{"data":{"id":"job","status":"done","text":"audio text","cost":0.125}}"""),
            "/v1/transcripts/job" => Json("{}", HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var image = await host.PostAsync("/api/chat", """
            {"model":"learnya/image","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"snow"}]}]}
            """, Ly);
        Assert.Contains("AQID", await GatewayTests.Success(image));
        using var ocr = await host.PostAsync("/api/chat", """
            {"model":"neuroblock/extract-document","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}]}
            """, Nb);
        Assert.Contains("nova_ocr_image", await GatewayTests.Success(ocr));
        using var transcript = await host.PostAsync("/api/chat", """
            {"model":"transcrevo/trv-1","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Tr);
        var output = await GatewayTests.Success(transcript);
        Assert.Contains("audio text", output);
        Assert.Contains("0.00125", output);
        Assert.Equal("DELETE", host.Requests.Last().Method);
    }

    private static HttpResponseMessage Wave() => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } };

    [Fact]
    public async Task NeuroBlock_forwards_explicit_native_search_and_uses_separate_synchronous_OCR_authentication()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/external/extract-document" => Json("""{"text":"invoice","ocr_method":"pymupdf"}"""),
            "/v1/audio/speech" => Wave(),
            "/v1/audio/transcriptions" => Json("""{"text":"hello","duration":1.25,"language":"en","usage":{"seconds":1.25}}"""),
            _ => Reply(r)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"neuroblock/neuroai-27b","messages":[{"role":"user","content":"search"}],
            "providerOptions":{"neuroblock":{"allowed_tools":["web_search","rag"],"dataset_uuids":["docs"],"top_k":5}}}
            """, Nb);
        await GatewayTests.Success(chat);
        var search = Assert.Single(host.Requests).Body!;
        Assert.Equal("web_search", (string?)search["allowed_tools"]![0]);
        Assert.Equal("docs", (string?)search["dataset_uuids"]![0]);
        Assert.Null(search["tools"]);
        using var ocr = await host.PostAsync("/v1/chat/completions", """
            {"model":"neuroblock/extract-document","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"invoice.pdf","file_data":"data:application/pdf;base64,AQID"}}]}]}
            """, Nb);
        var result = await Read(ocr);
        Assert.Equal("invoice", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Contains("pymupdf", result["providerMetadata"]!["neuroblock"]!.ToJsonString());
        var file = Assert.Single(host.Requests, r => r.Path == "/api/v1/external/extract-document");
        Assert.Equal(Nb.Item2, file.Headers["X-API-Key"]);
        Assert.False(file.Headers.ContainsKey("Authorization"));
        Assert.Contains("invoice.pdf", file.RawBody!);
        Assert.DoesNotContain("name=model", file.RawBody!);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"neuroblock/tts-1","input":"hola","voice":"ef_dora"}""", Nb);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("wav", (string?)host.Requests.Last().Body!["response_format"]);
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"neuroblock/whisper-1","mediaType":"audio/wav","audio":"AQID"}""", Nb);
        Assert.Equal(1.25, (double?)(await Read(transcript))["usage"]!["seconds"]);
        Assert.Contains("whisper-1", host.Requests.Last().RawBody!);
    }
}
