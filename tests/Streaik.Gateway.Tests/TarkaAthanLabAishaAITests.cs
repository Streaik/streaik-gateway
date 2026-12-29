using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class TarkaAthanLabAishaAITests
{
    private static readonly (string, string) Tarka = ("x-tarka-key", "tarka-test-key");
    private static readonly (string, string) Athan = ("x-athanlab-key", "athan-test-key");
    private static readonly (string, string) Aisha = ("x-aishaai-key", "aisha-test-key");
    private const string Job = "8f14e45fceea167a5a36dedd4bea2543";
    private const string JobPath = "/api/v1/speech/" + Job;
    private const string Catalog = """
        {"object":"list","data":[{"id":"deepseek-v4.1-flash"},{"id":"kokoro"},{"id":"qwen3-tts"},{"id":"whisper-large-v3"},
        {"id":"shrota-swara"},{"id":"glm-ocr"},{"id":"pp-doclayout-v3"},{"id":"nemotron-3.5-embed-8b"},
        {"id":"nemotron-3.5-rerank-8b"},{"id":"mira-v1"},{"id":"pplx-decider-v1.3"}]}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(request => request.Path == "/v1/models" ? FixtureHost.Json(Catalog) : respond(request), tarkaAthanLabAishaAI: true);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Wave() => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } };

    private static HttpResponseMessage Pending(string json, HttpStatusCode status = HttpStatusCode.Accepted)
    {
        var response = FixtureHost.Json(json, status);
        response.Headers.RetryAfter = new(TimeSpan.Zero);
        return response;
    }

    [Fact]
    public async Task Discovery_is_key_scoped_and_unlisted_aliases_are_not_invoked()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/models" when request.Headers["Authorization"] == "Bearer tarka-test-key" => FixtureHost.Json(Catalog),
            "/v1/models" => FixtureHost.Json("""{"data":[]}"""),
            "/api/v1/voices" when request.Headers["X-API-Key"] == Athan.Item2 => FixtureHost.Json("""
                {"default_voice_id":"official","data":[{"id":"official","name":"Narrator","is_default":true,"source":"athanlab"},
                {"id":"custom","name":"My voice","source":"user"},{"id":"custom"},{"id":"../bad"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }, tarkaAthanLabAishaAI: true);
        using var unkeyed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unkeyed);
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Tarka, Athan, Aisha);
        var models = (await Read(keyed))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("decision", (string?)models["tarka/mira-v1"]!["type"]);
        Assert.Equal("transcription", (string?)models["tarka/shrota-swara"]!["type"]);
        Assert.Equal("translate", (string?)models["tarka/whisper-large-v3/translate"]!["tags"]![0]);
        foreach (var id in new[] { "athanlab/tts/custom", "athanlab/tts/official", "tarka/kokoro/af_heart", "aishaai/tts/uz/Gulnoza" })
            Assert.Equal("voice", (string?)models[id]!["tags"]![0]);
        Assert.DoesNotContain("athanlab/tts/../bad", models.Keys);
        Assert.DoesNotContain("tarka/piper", models.Keys);
        Assert.DoesNotContain("realtime", models["tarka/shrota-swara"]!.ToJsonString());
        using var denied = await host.PostAsync("/v1/audio/speech", """{"model":"tarka/kokoro/af_heart","input":"hi"}""", (Tarka.Item1, "other-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain(host.Requests, request => request.Method == "POST");
    }

    [Fact]
    public async Task Tarka_uses_native_text_streams_and_keeps_structured_document_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/ocr" => FixtureHost.Json("""{"text":"# Report","pages":[{"blocks":[{"label":"title"}]}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}"""),
            "/v1/document/layout" => FixtureHost.Json("""{"regions":[{"bbox":{"x_min":12},"reading_order":0}]}"""),
            _ => FixtureHost.Reply(request)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"tarka/glm-ocr","stream":true,"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}
            """, Tarka);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"tarka/deepseek-v4.1-flash","input":"hello","store":false,"reasoning":{"effort":"low"}}
            """, Tarka);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/responses").Body!;
        Assert.Equal("deepseek-v4.1-flash", (string?)sent["model"]);
        Assert.Equal("low", (string?)sent["reasoning"]!["effort"]);
        using var page = await host.PostAsync("/v1/chat/completions", """
            {"model":"tarka/glm-ocr","include":["blocks"],"messages":[{"role":"user","content":[{"type":"text","text":"read"},
            {"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}},{"type":"image_url","image_url":{"url":"data:image/png;base64,BAUG"}}]}]}
            """, Tarka);
        var parsed = await Read(page);
        Assert.Equal(6, (int?)parsed["usage"]!["total_tokens"]);
        Assert.Contains("title", parsed["providerMetadata"]!["tarka"]!.ToJsonString());
        var ocr = Assert.Single(host.Requests, r => r.Path == "/v1/ocr").Body!;
        Assert.Equal("BAUG", (string?)ocr["images"]![1]);
        Assert.Equal("read", (string?)ocr["prompt"]);
        Assert.Null(ocr["stream"]);
        using var layout = await host.PostAsync("/api/chat", """
            {"model":"tarka/pp-doclayout-v3","messages":[{"id":"m","role":"user","parts":[{"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}]}
            """, Tarka);
        Assert.Contains("x_min", await GatewayTests.Success(layout));
        Assert.Single(host.Requests, r => r.Path == "/v1/document/layout");
        Assert.All(host.Requests, r => Assert.Equal("Bearer tarka-test-key", r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Tarka_streams_responses_and_keeps_chat_tools_and_provider_options()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"tarka/deepseek-v4.1-flash","messages":[{"role":"user","content":"test"}],
            "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],
            "providerOptions":{"tarka":{"reasoning_effort":"high"}}}
            """, Tarka);
        await GatewayTests.Success(chat);
        var body = Assert.Single(host.Requests, r => r.Path == "/v1/chat/completions").Body!;
        Assert.Equal("lookup", (string?)body["tools"]![0]!["function"]!["name"]);
        Assert.Equal("high", (string?)body["reasoning_effort"]);
        Assert.Null(body["providerOptions"]);
        using var stream = await host.PostAsync("/v1/responses", """
            {"model":"tarka/deepseek-v4.1-flash","input":"test","stream":true,"store":false}
            """, Tarka);
        Assert.Contains("response.completed", await GatewayTests.Success(stream));
        Assert.True(Assert.Single(host.Requests, r => r.Path == "/v1/responses").Stream);
    }

    [Fact]
    public async Task Tarka_retrieval_keeps_images_negative_logits_and_usage_without_estimated_cost()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""{"model":"nemotron-3.5-embed-8b","object":"list","data":[{"object":"embedding","index":0,"embedding":[1,0]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
            "/v1/rerank" => FixtureHost.Json("""{"model":"nemotron-3.5-rerank-8b","results":[{"index":1,"relevance_score":-1.2}],"usage":{"prompt_tokens":9,"total_tokens":9}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embed = await host.PostAsync("/v1/embeddings", """
            {"model":"tarka/nemotron-3.5-embed-8b","dimensions":2,"input_type":"passage","input":{"image":"data:image/png;base64,AQID","text":"page"}}
            """, Tarka);
        Assert.Equal(8, (int?)(await Read(embed))["usage"]!["prompt_tokens"]);
        Assert.Equal("page", (string?)Assert.Single(host.Requests, r => r.Path == "/v1/embeddings").Body!["input"]!["text"]);
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"tarka/nemotron-3.5-rerank-8b","query":"page","documents":{"type":"object","values":[{"text":"other"},{"image":"data:image/png;base64,AQID"}]},"topN":1}
            """, Tarka);
        var result = await Read(rank);
        Assert.Equal(-1.2, (double?)result["ranking"]![0]!["relevanceScore"]);
        Assert.Equal(9, (int?)result["providerMetadata"]!["tarka"]!["usage"]!["total_tokens"]);
        Assert.Null(result["providerMetadata"]!["gateway"]);
        Assert.Equal(1, (int?)Assert.Single(host.Requests, r => r.Path == "/v1/rerank").Body!["top_n"]);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.0012")]
    [InlineData(null)]
    public async Task Tarka_decisions_preserve_keyed_answers_and_only_report_actual_charges(string? charge)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            var question = Assert.Single(request.Body!["questions"]!.AsObject());
            Assert.Equal("noul", (string?)question.Value!["type"]);
            var usage = new JsonObject { ["input_tokens"] = 21, ["output_tokens"] = 1 };
            if (charge != null) usage["cost"] = JsonNode.Parse(charge);
            return FixtureHost.Json(new JsonObject { ["model"] = "mira-v1", ["id"] = "gen-dec-1", ["provider"] = "Tarka", ["usage"] = usage,
                ["answers"] = new JsonObject { [question.Key] = new JsonObject { ["type"] = "noul", ["noul"] = 0.6, ["escalate"] = true } } }.ToJsonString());
        });
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"tarka/mira-v1","state":[{"type":"text","text":"evidence"}],"questions":{"flag":{"type":"boolean","criteria":{"true":"yes","false":"no"}}}}
            """, Tarka);
        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"tarka/mira-v1","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Is it present?"}]}
            """, Tarka);
        foreach (var item in new[] { sdk, native })
        {
            var metadata = (await Read(item))["providerMetadata"]!;
            Assert.Contains("escalate", metadata["tarka"]!.ToJsonString());
            Assert.Equal(charge, metadata["gateway"]?["cost"]?.ToJsonString());
        }
    }

    [Fact]
    public async Task Tarka_speech_voices_and_whisper_translation_use_native_audio_routes()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/speech" => Wave(),
            "/v1/audio/translations" => FixtureHost.Json("""{"text":"hello"}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"source","duration":1.5}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var speech = await host.PostAsync("/api/chat", """
            {"model":"tarka/kokoro/af_heart","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}
            """, Tarka);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/audio/speech").Body!;
        Assert.Equal("kokoro", (string?)sent["model"]);
        Assert.Equal("af_heart", (string?)sent["voice"]);
        using var custom = await host.PostAsync("/v1/audio/speech", """
            {"model":"tarka/qwen3-tts","input":"hi","voice":{"id":"voice_0123456789abcdef0123456789abcdef"},"response_format":"wav"}
            """, Tarka);
        Assert.Equal(HttpStatusCode.OK, custom.StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1,2]), "file", "test.mp3");
        form.Add(new StringContent("tarka/whisper-large-v3/translate"), "model");
        form.Add(new StringContent("ne"), "language");
        using var translated = await host.PostFormAsync("/v1/audio/transcriptions", form, Tarka);
        Assert.Equal("hello", (string?)(await Read(translated))["text"]);
        var upload = Assert.Single(host.Requests, r => r.Path == "/v1/audio/translations").RawBody!;
        Assert.Contains("whisper-large-v3", upload);
        Assert.DoesNotContain("language", upload);
        Assert.DoesNotContain("/translate", upload);
        using var source = await host.PostAsync("/api/transcriptions", """{"model":"tarka/shrota-swara","audio":"AQID","mediaType":"audio/wav"}""", Tarka);
        Assert.Equal(1.5, (double?)(await Read(source))["durationInSeconds"]);
    }

    [Fact]
    public async Task AthanLab_creates_once_polls_and_downloads_with_the_key_without_leaking_balance()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/speech" => Pending($$"""{"id":"{{Job}}","status":"processing"}"""),
            JobPath => FixtureHost.Json($$$"""
                {"id":"{{{Job}}}","status":"succeeded","usage":{"characters_charged":8,"characters_refunded":1},
                "audio":{"url":"{{{JobPath}}}/audio","format":"wav","duration_seconds":1.1}}
                """),
            JobPath + "/audio" => Wave(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"athanlab/tts/narrator","text":"hello","outputFormat":"wav","providerOptions":{"athanlab":{"number_mode":"digits","metadata":{"order":"123"}}}}
            """, Athan, ("Idempotency-Key", "one-request"));
        var result = await Read(response);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal(1, (int?)result["usage"]!["characters_refunded"]);
        Assert.Null(result["providerMetadata"]!["gateway"]);
        Assert.DoesNotContain("balance", result.ToJsonString());
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal(Athan.Item2, r.Headers["X-API-Key"]));
        var create = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("one-request", create.Headers["Idempotency-Key"]);
        Assert.Equal("narrator", (string?)create.Body!["voice_id"]);
        Assert.Equal("digits", (string?)create.Body["number_mode"]);
        Assert.Equal("123", (string?)create.Body["metadata"]!["order"]);
        Assert.Null(create.Body["model"]);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("succeeded")]
    public async Task AthanLab_never_downloads_failed_cancelled_or_cross_origin_audio(string status)
    {
        await using var host = await Start(r => r.Path == "/api/v1/speech" ? Pending($$"""{"id":"{{Job}}","status":"processing"}""")
            : FixtureHost.Json($$$"""{"id":"{{{Job}}}","status":"{{{status}}}","audio":{"url":"https://elsewhere.invalid/file.wav"}}"""));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"athanlab/tts","input":"hello"}""", Athan);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("uz", false)]
    [InlineData("uz", true)]
    [InlineData("en", false)]
    [InlineData("ru", false)]
    public async Task Aisha_speech_filters_fields_for_each_flow(string language, bool custom)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/tts/post/" => FixtureHost.Json("""{"audio_path":"/media/tts_audios/a.wav"}""", HttpStatusCode.Created),
            "/media/tts_audios/a.wav" => Wave(),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"aishaai/tts","input":"hello","language":"{{{language}}}","mood":"Happy","speed":1.2, "voice":{{{(custom ? "\"12\"" : "null")}}}}
            """, Aisha);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
        var form = Assert.Single(host.Requests, r => r.Method == "POST").RawBody!;
        Assert.Contains("transcript", form);
        Assert.Equal(custom, form.Contains("voice_id"));
        Assert.Equal(language == "uz" && !custom, form.Contains("Gulnoza"));
        Assert.Equal(language == "uz" && !custom, form.Contains("Happy"));
        Assert.Equal(language == "uz", form.Contains("speed"));
    }

    [Fact]
    public async Task AthanLab_client_cancellation_stops_the_current_job_without_resubmitting()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Path == JobPath + "/cancel" && request.Method == "POST")
            {
                cancelled.TrySetResult();
                return FixtureHost.Json("""{"status":"cancelled"}""");
            }
            if (request.Path == JobPath) polling.TrySetResult();
            return Pending($$"""{"id":"{{Job}}","status":"processing"}""", request.Method == "POST" ? HttpStatusCode.Accepted : HttpStatusCode.OK);
        });
        using var cancel = new CancellationTokenSource();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/speech")
            { Content = new StringContent("""{"model":"athanlab/tts","text":"hello"}""", System.Text.Encoding.UTF8, "application/json") };
        message.Headers.Add(Athan.Item1, Athan.Item2);
        var request = host.Client.SendAsync(message, cancel.Token);
        await polling.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(host.Requests, r => r.Path == "/api/v1/speech");
        Assert.Single(host.Requests, r => r.Path == JobPath + "/cancel");
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/audio", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Speech_only_providers_use_the_existing_messages_and_responses_bridges()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/tts/post/" => FixtureHost.Json("""{"audio_path":"/media/tts_audios/a.wav"}""", HttpStatusCode.Created),
            "/api/v1/speech" => FixtureHost.Json($$$"""
                {"id":"{{{Job}}}","status":"succeeded","audio":{"url":"{{{JobPath}}}/audio","format":"wav"}}
                """, HttpStatusCode.Accepted),
            "/media/tts_audios/a.wav" or JobPath + "/audio" => Wave(),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var message = await host.PostAsync("/v1/messages", """
            {"model":"aishaai/tts/en","max_tokens":32,"messages":[{"role":"user","content":"hello"}]}
            """, Aisha);
        Assert.Contains("data:audio/wav;base64,AQID", await GatewayTests.Success(message));
        using var response = await host.PostAsync("/v1/responses", """{"model":"athanlab/tts/narrator","input":"hello"}""", Athan);
        Assert.Contains("data:audio/wav;base64,AQID", await GatewayTests.Success(response));
        Assert.Equal("narrator", (string?)Assert.Single(host.Requests, r => r.Path == "/api/v1/speech").Body!["voice_id"]);
    }

    [Fact]
    public async Task AthanLab_replayed_job_keeps_native_usage_without_resubmitting_or_exposing_balance()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == JobPath + "/audio") return Wave();
            Assert.Equal("/api/v1/speech", r.Path);
            var replay = FixtureHost.Json($$$"""
                {"id":"{{{Job}}}","status":"succeeded","usage":{"characters_charged":8,"characters_refunded":0},
                 "balance":{"spendable_chars":10234},"audio":{"url":"{{{JobPath}}}/audio","format":"wav"}}
                """, HttpStatusCode.Accepted);
            replay.Headers.Add("Idempotent-Replayed", "true");
            return replay;
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"athanlab/tts","text":"hi","outputFormat":"wav"}""", Athan, ("Idempotency-Key", "replay"));
        var result = await Read(speech);
        Assert.True((bool)result["providerMetadata"]!["athanlab"]!["idempotent_replayed"]!);
        Assert.Equal(8, (int?)result["usage"]!["characters_charged"]);
        Assert.DoesNotContain("spendable_chars", result.ToJsonString());
        Assert.Null(result["providerMetadata"]!["gateway"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("https://other.invalid/media/tts.wav")]
    [InlineData("//other.invalid/media/tts.wav")]
    [InlineData("/media/../api/v1/stt/get/")]
    public async Task Aisha_rejects_audio_locations_outside_provider_media(string path)
    {
        await using var host = await Start(r => FixtureHost.Json(new JsonObject { ["audio_path"] = path }.ToJsonString(), HttpStatusCode.Created));
        using var response = await host.PostAsync("/api/speech", """{"model":"aishaai/tts","text":"hi"}""", Aisha);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("/api/v1/tts/post/", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Aisha_queued_speech_and_long_transcription_poll_record_ids_and_preserve_details()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/tts/post/" => Pending("""{"status":"PENDING","id":184,"task_id":"tts-task"}"""),
            "/api/v1/tts/status/184/" => FixtureHost.Json("""{"id":184,"status":"SUCCESS","characters":42,"audio_path":"/media/tts_audios/a.wav"}"""),
            "/media/tts_audios/a.wav" => Wave(),
            "/api/v1/stt/post/" => FixtureHost.Json("""{"transcript":"short","duration":3.1}"""),
            "/api/v2/stt/post/" => Pending("""{"id":901,"status":"PENDING","task_id":"long-task"}""", HttpStatusCode.OK),
            "/api/v2/stt/get/901/" => FixtureHost.Json("""{"id":901,"status":"SUCCESS","transcript":"long","summary":"summary","duration":612.4,"diarization":[{"speaker":1}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"aishaai/tts/uz/Gulnoza","text":"hello","providerOptions":{"aishaai":{"webhook_notification_url":"https://example.com/notify"}}}
            """, Aisha);
        var spoken = await Read(speech);
        Assert.Equal(42, (int?)spoken["usage"]!["characters"]);
        Assert.Null(spoken["providerMetadata"]!["gateway"]);
        using var shortForm = new MultipartFormDataContent();
        shortForm.Add(new ByteArrayContent([1,2]), "file", "test.mp3");
        shortForm.Add(new StringContent("aishaai/stt/v1"), "model");
        using var shortResult = await host.PostFormAsync("/v1/audio/transcriptions", shortForm, Aisha);
        Assert.Equal("short", (string?)(await Read(shortResult))["text"]);
        using var longResult = await host.PostAsync("/api/transcriptions", """
            {"model":"aishaai/stt/v2","audio":"AQID","mediaType":"audio/mpeg","providerOptions":{"aishaai":{"has_diarization":true,"has_offset":false,"is_meeting":true,"is_summary":true,"title":"call"}}}
            """, Aisha);
        var parsed = await Read(longResult);
        Assert.Equal(612.4, (double?)parsed["durationInSeconds"]);
        var raw = parsed["providerMetadata"]!["aishaai"]!;
        Assert.Equal("long-task", (string?)raw["task_id"]);
        Assert.Equal("summary", (string?)raw["summary"]);
        Assert.Equal(1, (int?)raw["diarization"]![0]!["speaker"]);
        var form = Assert.Single(host.Requests, r => r.Path == "/api/v2/stt/post/").RawBody!;
        Assert.Matches("name=\"?audio\"?; filename=", form);
        Assert.Matches("name=\"?has_offset\"?\\r\\n\\r\\nfalse", form);
        Assert.Contains("is_meeting", form);
        Assert.All(host.Requests, r => Assert.Equal(Aisha.Item2, r.Headers["X-Api-Key"]));
    }
}
