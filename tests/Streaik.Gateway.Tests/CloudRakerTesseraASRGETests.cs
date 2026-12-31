using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class CloudRakerTesseraASRGETests
{
    private static readonly (string, string) Cloud = ("X-CloudRaker-Key", "cr-fixture"), Org = ("X-CloudRaker-Organization", "acme-1"),
        Tessera = ("X-Tessera-Key", "sk-tessera-fixture"), Asr = ("X-ASRGE-Key", "42|fixture");
    private const string Parse = """{"model":"cloudraker/parse","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"a b.pdf","file_data":"data:application/pdf;base64,QUJD"}}]}]}""";
    private const string AsrRequest = """{"model":"asrge/transcribe","audio":"QUJD","mediaType":"audio/wav","timestampGranularities":["segment"],"providerOptions":{"asrge":{"language":"ka","correction":"spoken"}}}""";
    private const string Queued = """{"id":"job_1","status":"queued","output":null}""";
    private const string AsrQueued = """{"id":"audio-1","status":"queued","result_url":"https://foreign.example/never"}""";

    private sealed class Clock(bool pause = false) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, pause || dueTime >= TimeSpan.FromMinutes(1) ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
    }

    private sealed class Meter : IUsageWriter, IUsageUserIdResolver
    {
        public readonly TaskCompletionSource<UsageRecord> Row = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Resolve(ClaimsPrincipal? principal) => "fixture";
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            Row.TrySetResult(record);
            return Task.CompletedTask;
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> reply, bool headerAuth = true, Meter? meter = null, bool pause = false)
        => StartAsync(reply, services =>
            {
                services.AddCloudRaker().AddASRGE().AddTessera().AddSingleton<TimeProvider>(new Clock(pause));
                if (meter != null) services.AddSingleton<IUsageWriter>(meter).AddSingleton<IUsageUserIdResolver>(meter).AddSingleton<UsageRecorder>();
            },
            configureHost: builder =>
            {
                builder.Configuration["Providers:cloudraker:Organization"] = "host-org";
                builder.Configuration["Providers:cloudraker:ApiKey"] = "host-secret";
            }, headerAuth: headerAuth, fixtureProviderSettings: false,
            additionalHttpClients: ["cloudraker", "cloudraker-delivery", "asrge", "tessera"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_uses_static_ids_and_model_specific_voices_without_upstream_calls()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        var models = (await Read(await host.GetAsync("/v1/models", Cloud, Org, Tessera, Asr)))["data"]!.AsArray()
            .ToDictionary(row => (string)row!["id"]!, row => row!);
        Assert.Equal("language", (string?)models["cloudraker/parse"]["type"]);
        Assert.Equal("extraction", (string?)models["cloudraker/extract"]["type"]);
        Assert.Equal("transcription", (string?)models["cloudraker/transcribe"]["type"]);
        Assert.Equal("transcription", (string?)models["asrge/transcribe"]["type"]);
        Assert.Equal(87, models.Keys.Count(k => k.StartsWith("tessera/")));
        Assert.Equal(36, models.Keys.Count(k => k.StartsWith("tessera/qwen3-tts/")));
        Assert.Equal(41, models.Keys.Count(k => k.StartsWith("tessera/kokoro-82m/")));
        Assert.Contains("tessera/kokoro-82m/af_alloy", models.Keys);
        Assert.Contains("tessera/kokoro-82m/am_echo", models.Keys);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Parse_waits_for_ready_and_success_then_fetches_both_assets_without_credentials()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v2/files?name=a%20b.pdf" => Json("""{"id":"file_1","status":"processing"}""", HttpStatusCode.Created),
            "/v2/files/file_1" => Json("""{"id":"file_1","status":"ready"}"""),
            "/v2/parse" => Json(Queued, HttpStatusCode.Accepted),
            "/v2/jobs/job_1" => Json("""{"id":"job_1","status":"succeeded","output":{"output":{"markdownUrl":"https://assets.example/doc.md?sig=private","jsonUrl":"https://assets.example/doc.json"}},"usage":{"units":{"page_parsed":1},"credits":2}}"""),
            "/doc.md?sig=private" => new(HttpStatusCode.OK) { Content = new StringContent("# Invoice") },
            "/doc.json" => Json("""{"pages":[{"page":1}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Read(await host.PostAsync("/v1/chat/completions", Parse, Cloud, Org, ("Idempotency-Key", "abc")));
        Assert.Equal("# Invoice", (string?)result["choices"]![0]!["message"]!["content"]);
        var details = result["providerMetadata"]!["cloudraker"]!;
        Assert.Equal(2, (int)details["usage"]!["credits"]!);
        Assert.Equal(1, (int)details["files"]![0]!["response"]!["pages"]![0]!["page"]!);
        Assert.DoesNotContain("private", result.ToJsonString());
        var sent = host.Requests.ToArray();
        Assert.Equal(6, sent.Length);
        Assert.Equal("ABC", sent[0].RawBody);
        Assert.Equal(3L, sent[0].ContentLength);
        Assert.Equal("application/pdf", sent[0].ContentType);
        Assert.True((bool)sent[2].Body!["file"]!["ephemeral"]!);
        Assert.Equal("abc", Assert.Single(sent, r => r.Headers.ContainsKey("Idempotency-Key")).Headers["Idempotency-Key"]);
        Assert.All(sent.Take(4), r => { Assert.Equal("acme-1.cloudraker.run", r.Host); Assert.Equal("Bearer cr-fixture", r.Headers["Authorization"]); });
        Assert.All(sent, r => Assert.False(r.Headers.ContainsKey(Org.Item1)));
        Assert.All(sent.Skip(4), r => { Assert.Equal("assets.example", r.Host); Assert.False(r.Headers.ContainsKey("Authorization")); });
    }

    [Fact]
    public async Task Tenant_is_required_and_cannot_override_the_host_or_inject_a_path()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        foreach (var input in new[] { "evil.example", "x@evil", "a/b", "-org", "" })
            Assert.Equal(HttpStatusCode.BadRequest, (await host.PostAsync("/v1/chat/completions", Parse, Cloud, (Org.Item1, input))).StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Host_credentials_and_inline_parse_use_document_chat()
    {
        await using var host = await Start(r => Json("""{"status":"succeeded","output":{"output":{"markdown":"Inline","json":{"pages":[]}}}}"""), headerAuth: false);
        var wire = await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"cloudraker/parse","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"https://files.example/doc.pdf"}]}]}""", Cloud, Org));
        Assert.Contains("Inline", wire);
        Assert.Contains("cloudraker_parse", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("host-org.cloudraker.run", sent.Host);
        Assert.Equal("Bearer host-secret", sent.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("expired")]
    [InlineData("needs_input")]
    [InlineData("succeeded")]
    public async Task Never_return_incomplete_jobs(string status)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v2/transcribe" => Json(Queued, HttpStatusCode.Accepted),
            "/v2/jobs/job_1" => Json($$"""{"id":"job_1","status":"{{status}}","output":null}"""),
            "/v2/jobs/job_1/cancel" => Json("{}", HttpStatusCode.Conflict),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"cloudraker/transcribe","audio":"https://files.example/test.wav","mediaType":"audio/wav"}""", Cloud, Org);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(status == "needs_input" ? 3 : 2, host.Requests.Count);
    }

    [Fact]
    public async Task Extraction_uses_native_schema_and_case_sensitive_values_and_preserves_citations()
    {
        await using var host = await Start(r => Json("""{"status":"succeeded","output":{"config":{"schema":{"type":"object"}},"output":{"value":{"Amount":125,"amount":"raw"},"citations":{"Amount":[{"fileId":"file_1","confidence":5,"page":0}]}}},"usage":{"credits":3}}"""));
        var result = await Read(await host.PostAsync("/api/extractions", """
            {"model":"cloudraker/extract","state":[{"type":"file","mediaType":"application/pdf","data":{"type":"reference","reference":{"cloudraker":"file_1"}}}],
             "fields":{"Amount":{"type":"number"},"amount":{"type":"text"}},"providerOptions":{"cloudraker":{"citations":true,"judge":true}}}
            """, Cloud, Org));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v2/extract", sent.Path);
        Assert.Null(sent.Body!["file"]!["ephemeral"]);
        Assert.Equal("number", (string?)sent.Body["schema"]!["properties"]!["Amount"]!["type"]);
        Assert.Equal(125, (int)result["answers"]!["Amount"]!["value"]!);
        Assert.Equal("raw", (string?)result["answers"]!["amount"]!["value"]);
        Assert.Equal(0, (int)result["answers"]!["Amount"]!["source"]!["part"]!);
        Assert.Equal(5, (int)result["providerMetadata"]!["cloudraker"]!["output"]!["output"]!["citations"]!["Amount"]![0]!["confidence"]!);
    }

    [Fact]
    public async Task Signed_transcript_keeps_speakers_and_untimed_words_without_inventing_times()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v2/transcribe" => Json("""{"status":"succeeded","output":{"output":{"jsonUrl":"https://assets.example/result"}},"usage":{"credits":1}}"""),
            "/result" => Json("""{"language":"en","segments":[{"text":"One","speaker":"A","start":0.5,"end":1,"words":[{"word":"One","start":0.5,"end":1,"speaker":"A"}]},{"text":"two","start":1,"end":2,"words":[{"word":"two"}]}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Read(await host.PostAsync("/api/transcriptions", """{"model":"cloudraker/transcribe","audio":"https://files.example/input.wav","mediaType":"audio/wav"}""", Cloud, Org));
        Assert.Equal("One two", (string?)result["text"]);
        Assert.Single(result["words"]!.AsArray());
        Assert.Equal(0.5, (double)result["segments"]![0]!["startSecond"]!);
        Assert.Contains("speaker", result["providerMetadata"]!.ToJsonString());
        Assert.Equal(1, (int)result["usage"]!["credits"]!);
    }

    [Fact]
    public async Task ASR_bearer_only_polls_original_job_and_keeps_raw_timings_and_terminal_GEL()
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/api/audio/process" => Json(AsrQueued, HttpStatusCode.Accepted),
            "/api/audio/process/audio-1?segments=1" when ++polls == 1 => Json("""{"status":"processing"}"""),
            "/api/audio/process/audio-1?segments=1" => Json("""{"status":"done","transcript":"Hi!","raw_transcript":"hi","duration_s":1.25,"cost_gel":0.0171,"currency":"GEL","language":"ka","segments":[{"start":0.25,"end":1,"text":"hi"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Read(await host.PostAsync("/api/transcriptions", AsrRequest, Asr));
        Assert.Equal("Hi!", (string?)result["text"]);
        Assert.Equal("hi", (string?)result["segments"]![0]!["text"]);
        Assert.Equal(0.25, (double)result["segments"]![0]!["startSecond"]!);
        Assert.Equal(0.0171m, (decimal)result["usage"]!["cost_gel"]!);
        Assert.Equal("GEL", (string?)result["providerMetadata"]!["asrge"]!["currency"]);
        Assert.DoesNotContain("usd", result.ToJsonString().ToLowerInvariant());
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r => { Assert.Equal("asr.ge", r.Host); Assert.Equal("Bearer 42|fixture", r.Headers["Authorization"]); Assert.Equal("application/json", r.Headers["Accept"]); });
        var upload = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Contains("media", upload.RawBody);
        Assert.Contains("spoken", upload.RawBody);
        Assert.Contains("ka", upload.RawBody);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expired_token_is_not_renewed_or_retried(bool onSubmit)
    {
        await using var host = await Start(r => !onSubmit && r.Method == "POST" ? Json(AsrQueued, HttpStatusCode.Accepted)
            : Json("""{"error":"expired"}""", HttpStatusCode.Unauthorized));
        using var response = await host.PostAsync("/api/transcriptions", AsrRequest, Asr);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(onSubmit ? 1 : 2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.StartsWith("/api/audio/process", r.Path));
    }

    [Theory]
    [InlineData("failed", 502)]
    [InlineData("rejected", 422)]
    [InlineData("queued", 504)]
    public async Task ASR_stops_at_terminal_status_or_poll_bound_without_resubmitting(string status, int code)
    {
        var meter = new Meter();
        var amount = status == "failed" ? 0.0123m : 0m;
        await using var host = await Start(r => r.Method == "POST" ? Json(AsrQueued, HttpStatusCode.Accepted)
            : Json(System.Text.Json.JsonSerializer.Serialize(new { status, cost_gel = amount, currency = "GEL" })), meter: meter);
        Assert.Equal(code, (int)(await host.PostAsync("/api/transcriptions", AsrRequest, Asr)).StatusCode);
        Assert.Equal(code == 504 ? 33 : 2, host.Requests.Count);
        Assert.Single(host.Requests, r => r.Method == "POST");
        if (code == 504) return;
        var row = await meter.Row.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(amount, row.Usage.GetProperty("cost_gel").GetDecimal());
        Assert.Equal(status, row.Usage.GetProperty("status").GetString());
        Assert.Null(row.Cost);
    }

    [Fact]
    public async Task Tessera_chat_aliases_embeddings_and_rerank_keep_native_ids_and_usage()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/chat/completions" => Reply(r),
            "/v1/embeddings" => Json("""{"object":"list","model":"Qwen/Qwen3-Embedding-8B","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":12,"total_tokens":12}}"""),
            "/v1/rerank" => Json("""{"id":"rank","results":[{"index":0,"relevance_score":0.01},{"index":1,"relevance_score":0.99}],"meta":{"billed_units":{"total_tokens":176},"tokens":{"input_tokens":176,"output_tokens":0}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        await GatewayTests.Success(await host.PostAsync("/v1/chat/completions", """{"model":"tessera/Qwen/Qwen4-35B-A3B","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://files.example/img.png"}}]}],"response_format":{"type":"json_object"}}""", Tessera));
        await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"tessera/Qwen/Qwen4-35B-A3B-thinking","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Tessera));
        var embedding = await Read(await host.PostAsync("/v1/embeddings", """{"model":"tessera/Qwen/Qwen3-Embedding-8B","input":["text"],"dimensions":512}""", Tessera));
        Assert.Equal(12, (int)embedding["usage"]!["total_tokens"]!);
        var rerank = await Read(await host.PostAsync("/api/rerank", """{"model":"tessera/Qwen/Qwen3-Reranker-4B","query":"q","documents":{"type":"text","values":["a","b"]},"topN":1}""", Tessera));
        Assert.Equal(1, (int)Assert.Single(rerank["ranking"]!.AsArray())!["index"]!);
        Assert.Equal(176, (int)rerank["providerMetadata"]!["tessera"]!["meta"]!["billed_units"]!["total_tokens"]!);
        var requests = host.Requests.ToArray();
        Assert.All(requests, r => { Assert.Equal("api.tesseraai.cloud", r.Host); Assert.Equal("Bearer sk-tessera-fixture", r.Headers["Authorization"]); });
        Assert.Equal("Qwen/Qwen4-35B-A3B", (string?)requests[0].Body!["model"]);
        Assert.Contains("image_url", requests[0].RawBody);
        Assert.Equal("Qwen/Qwen4-35B-A3B-thinking", (string?)requests[1].Body!["model"]);
        Assert.True(requests[1].Stream);
        Assert.Equal(512, (int)requests[2].Body!["dimensions"]!);
        Assert.Equal("Qwen/Qwen3-Reranker-4B", (string?)requests[3].Body!["model"]);
        Assert.Null(requests[3].Body!["top_n"]);
    }

    [Theory]
    [InlineData("nvidia/canary-1b-v2")]
    [InlineData("nvidia/parakeet-tdt-0.6b-v3")]
    [InlineData("whisper-large-v3")]
    [InlineData("whisper-large-v3-turbo")]
    public async Task Tessera_transcription_preserves_timing_speaker_and_duration(string model)
    {
        await using var host = await Start(r => Json("""{"language":"es","duration":1.25,"text":"Hola","segments":[{"speaker":"A","start":0.2,"end":1,"text":"Hola"}],"words":[{"speaker":"A","word":"Hola","start":0.2,"end":1}],"usage":{"type":"duration","seconds":1.25}}"""));
        var body = """{"model":"tessera/MODEL","audio":"QUJD","mediaType":"audio/mpeg","timestampGranularities":["segment","word"],"providerOptions":{"tessera":{"language":"es","diarize":true,"num_speakers":2}}}""".Replace("MODEL", model);
        var response = await Read(await host.PostAsync("/api/transcriptions", body, Tessera));
        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/transcriptions", request.Path);
        Assert.Contains(model, request.RawBody);
        Assert.Contains("verbose_json", request.RawBody);
        Assert.Contains("diarize", request.RawBody);
        Assert.Contains("num_speakers", request.RawBody);
        Assert.Equal(3, request.RawBody!.Split("timestamp_granularities[]").Length);
        Assert.Equal(1.25, (double)response["usage"]!["seconds"]!);
        Assert.Equal(0.2, (double)response["words"]![0]!["startSecond"]!);
        Assert.Equal("A", (string?)response["providerMetadata"]!["tessera"]!["segments"]![0]!["speaker"]);
    }

    [Fact]
    public async Task Tessera_enforces_Canary_language_and_Whisper_format_but_passes_native_subtitles_and_diarized_json()
    {
        await using var host = await Start(r => r.RawBody!.Contains("diarized_json")
            ? Json("""{"text":"Hi","segments":[{"speaker":"B","type":"transcript.text.segment","start":0,"end":1,"text":"Hi"}]}""")
            : Json("""{"text":"WEBVTT\n[A] Hi"}"""));
        async Task<HttpResponseMessage> Send(string model, string format)
        {
            using var form = new MultipartFormDataContent { { new StringContent("tessera/" + model), "model" },
                { new StringContent(format), "response_format" }, { new ByteArrayContent([1]), "file", "test.mp3" } };
            return await host.PostFormAsync("/v1/audio/transcriptions", form, Tessera);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("nvidia/canary-1b-v2", "json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("whisper-large-v3", "diarized_json")).StatusCode);
        Assert.Empty(host.Requests);
        Assert.Contains("WEBVTT", (string?)(await Read(await Send("whisper-large-v3-turbo", "vtt")))["text"]);
        Assert.Equal("B", (string?)(await Read(await Send("nvidia/parakeet-tdt-0.6b-v3", "diarized_json")))["segments"]![0]!["speaker"]);
    }

    [Fact]
    public async Task Tessera_speech_resolves_voice_models_passes_mixing_and_preserves_binary_audio()
    {
        await using var host = await Start(r => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3])
            { Headers = { ContentType = new("audio/mpeg") } } });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"tessera/kokoro-82m","input":"hi","voice":"af_bella(2)+af_sky(1)","speed":1.3}""", Tessera);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        Assert.Equal("audio/mpeg", speech.Content.Headers.ContentType?.MediaType);
        var chat = await GatewayTests.Success(await host.PostAsync("/api/chat", """{"model":"tessera/qwen3-tts/emma","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""", Tessera));
        Assert.Contains("AQID", chat);
        var sent = host.Requests.ToArray();
        Assert.Equal("af_bella(2)+af_sky(1)", (string?)sent[0].Body!["voice"]);
        Assert.Equal(1.3, (double)sent[0].Body!["speed"]!);
        Assert.Equal("qwen3-tts", (string?)sent[1].Body!["model"]);
        Assert.Equal("emma", (string?)sent[1].Body!["voice"]);
        Assert.All(sent, r => Assert.Equal("/v1/audio/speech", r.Path));
    }

    [Fact]
    public async Task CloudRaker_poll_limit_cancels_once_without_reupload_or_resubmission()
    {
        await using var host = await Start(r => r.Path.EndsWith("/cancel") ? Json("{}", HttpStatusCode.Conflict) : Json(Queued));
        using var result = await host.PostAsync("/api/transcriptions", """{"model":"cloudraker/transcribe","audio":"https://files.example/recording.wav","mediaType":"audio/wav"}""", Cloud, Org);
        Assert.Equal(HttpStatusCode.GatewayTimeout, result.StatusCode);
        Assert.Equal(120, host.Requests.Count(r => r.Method == "GET"));
        Assert.Equal(new[] { "/v2/transcribe", "/v2/jobs/job_1/cancel" }, host.Requests.Where(r => r.Method == "POST").Select(r => r.Path));
        Assert.False(host.Requests.Last().Headers.ContainsKey("Idempotency-Key"));
    }

    [Fact]
    public async Task Caller_cancellation_uses_a_fresh_token_to_cancel_only_the_pending_job()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/v2/jobs/job_1") polling.TrySetResult();
            if (r.Path == "/v2/jobs/job_1/cancel") cancelled.TrySetResult();
            return Json(Queued);
        }, pause: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transcriptions")
        {
            Content = new StringContent("""{"model":"cloudraker/transcribe","audio":"https://files.example/recording.wav","mediaType":"audio/wav"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Cloud.Item1, Cloud.Item2);
        request.Headers.Add(Org.Item1, Org.Item2);
        using var cancel = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancel.Token);
        await polling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Bearer cr-fixture", Assert.Single(host.Requests, r => r.Path.EndsWith("/cancel")).Headers["Authorization"]);
    }

    [Theory]
    [InlineData("http://assets.example/transcript")]
    [InlineData("https://127.0.0.1/transcript")]
    [InlineData("https://secret@assets.example/transcript")]
    public async Task Reject_untrusted_delivery_urls_before_sending_a_request(string url)
    {
        await using var host = await Start(r => Json(System.Text.Json.JsonSerializer.Serialize(new { status = "succeeded", output = new { output = new { jsonUrl = url } } })));
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"cloudraker/transcribe","audio":"https://files.example/input.wav","mediaType":"audio/wav"}""", Cloud, Org);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("qwen3-tts")]
    [InlineData("kokoro-82m")]
    public async Task Tessera_does_not_replace_upstream_voice_defaults(string model)
    {
        await using var host = await Start(r => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1])
            { Headers = { ContentType = new("audio/mpeg") } } });
        using var result = await host.PostAsync("/v1/audio/speech", $$"""{"model":"tessera/{{model}}","input":"test"}""", Tessera);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Null(Assert.Single(host.Requests).Body!["voice"]);
    }

    [Fact]
    public async Task Multipart_ASR_keeps_corrected_text_raw_segments_and_native_options()
    {
        await using var host = await Start(r => r.Method == "POST" ? Json(AsrQueued, HttpStatusCode.Accepted)
            : Json("""{"status":"done","transcript":"Hi!","raw_transcript":"hi","segments":[{"text":"hi","start":0.125,"end":1}],"language":"en","currency":"GEL","cost_gel":0.01}"""));
        using var form = new MultipartFormDataContent { { new StringContent("asrge/transcribe"), "model" },
            { new StringContent("grammar"), "correction" }, { new StringContent("verbose_json"), "response_format" },
            { new ByteArrayContent([1, 2, 3]), "file", "test.mp3" } };
        var result = await Read(await host.PostFormAsync("/v1/audio/transcriptions", form, Asr));
        Assert.Equal("Hi!", (string?)result["text"]);
        Assert.Equal(0.125, (double)result["segments"]![0]!["start"]!);
        Assert.Equal("hi", (string?)result["providerMetadata"]!["asrge"]!["raw_transcript"]);
        Assert.Contains("grammar", host.Requests.First().RawBody);
    }

    [Fact]
    public async Task CloudRaker_chat_link_uses_native_URL_and_returns_a_completed_tool_result()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v2/transcribe" => Json("""{"status":"succeeded","output":{"output":{"jsonUrl":"https://assets.example/result"}}}"""),
            "/result" => Json("""{"segments":[{"text":"Done","start":0,"end":1}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var wire = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"cloudraker/transcribe","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/mpeg","url":"https://files.example/a.mp3"}]}]}
            """, Cloud, Org));
        Assert.Equal("https://files.example/a.mp3", (string?)host.Requests.First().Body!["file"]!["url"]);
        Assert.Contains("transcribe_audio", wire);
        Assert.Contains("Done", wire);
    }

    [Fact]
    public async Task Multiple_files_use_one_extract_job_and_never_silently_select_the_first_document()
    {
        await using var host = await Start(r => Json("""{"status":"succeeded","output":{"output":{"documents":[{"fileId":"file_1","value":{"A":"first"}},{"fileId":"file_2","value":{"A":"second"}}]}}}"""));
        var result = await Read(await host.PostAsync("/api/extractions", """
            {"model":"cloudraker/extract","fields":{"A":{"type":"text"}},"state":[
             {"type":"file","mediaType":"application/pdf","data":{"type":"reference","reference":{"cloudraker":"file_1"}}},
             {"type":"file","mediaType":"application/pdf","data":{"type":"reference","reference":{"cloudraker":"file_2"}}}],
             "providerOptions":{"cloudraker":{"unit":"per_document","action":"invoice"}}}
            """, Cloud, Org));
        var request = Assert.Single(host.Requests).Body!;
        Assert.Null(request["file"]);
        Assert.Null(request["schema"]);
        Assert.Equal(2, request["files"]!.AsArray().Count);
        Assert.Equal("invoice", (string?)request["action"]);
        Assert.Equal(2, result["providerMetadata"]!["cloudraker"]!["output"]!["output"]!["documents"]!.AsArray().Count);
        Assert.Null(result["answers"]!["A"]!["value"]);
        Assert.NotEmpty(result["warnings"]!.AsArray());
    }
}
