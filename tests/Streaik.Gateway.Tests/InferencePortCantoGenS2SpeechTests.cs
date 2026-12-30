using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class InferencePortCantoGenS2SpeechTests
{
    private static readonly (string, string) Port = ("X-InferencePortAI-Key", "ipa_live_fixture");
    private static readonly (string, string) Canto = ("X-CantoGen-Key", "sk_live_fixture");
    private static readonly (string, string) S2 = ("X-S2Speech-Key", "fixture-aivision");
    private const string Models = """
        {"object":"list","data":[
          {"id":"lightning","input_modalities":["text","image"],"output_modalities":["text"],"context_length":128000,"max_output_length":32000},
          {"id":"lightning","output_modalities":["text"]},{"id":"paint","output_modalities":["image"]},
          {"id":"microsoft/decision-1","type":"decision"},{"id":"vendor/new","type":"decision"},
          {"id":"text-embedding-3-small","type":"embedding"},{"id":"wan-fast","type":"video"},
          {"id":"tts","type":"audio","capabilities":["tts","tts_timestamps"]},{"id":"rain","type":"audio","capabilities":["music_sfx"]},
          {"id":"asr","type":"audio","capabilities":["transcribe"]},{"id":"unsupported","type":"audio","capabilities":["voice_changer"]},
          {"id":"live","type":"realtime","output_modalities":["text"]},{"id":"mesh","type":"3d"}]}
        """;
    private const string SpeechJob = """{"model":"cantogen/cantogen-tts/sum","text":"Hello","providerOptions":{"cantogen":{"srt":true}}}""";
    private const string AsrJob = """{"model":"cantogen/cantogen-asr","audio":"AQID","mediaType":"audio/wav","providerOptions":{"cantogen":{"async":true,"vocabulary":[]}}}""";

    private sealed class Clock(bool pause = false) : TimeProvider
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waiting.TrySetResult();
            return base.CreateTimer(callback, state, pause ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, Clock? clock = null)
        => StartAsync(r => r.Path == "/v1/models" && r.Host == "api.inferenceport.ai" ? Json(Models) : handler(r), configure: services =>
        {
            services.AddInferencePortAI().AddCantoGen().AddS2Speech();
            services.AddSingleton<TimeProvider>(clock ?? new Clock());
        }, additionalHttpClients: ["inferenceportai", "inferenceportai-assets", "cantogen", "cantogen-assets", "s2speech"]);

    private static HttpResponseMessage Bytes(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await Success(response))!;

    [Fact]
    public async Task Configured_credentials_precede_documented_aliases()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IP_API_KEY"] = Port.Item2, ["CANTOGEN_API_KEY"] = Canto.Item2, ["AIVISION_API_KEY"] = S2.Item2
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddInferencePortAI().AddCantoGen().AddS2Speech();
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var credentials = scope.ServiceProvider.GetRequiredService<IProviderCredentials>();
        Assert.Equal(Port.Item2, credentials.GetApiKey("inferenceportai"));
        Assert.Equal(Canto.Item2, credentials.GetApiKey("cantogen"));
        Assert.Equal(S2.Item2, credentials.GetApiKey("s2speech"));
        config["INFERENCEPORTAI_API_KEY"] = "canonical";
        config["Providers:s2speech:ApiKey"] = "override";
        Assert.Equal("canonical", credentials.GetApiKey("inferenceportai"));
        Assert.Equal("override", credentials.GetApiKey("s2speech"));
    }

    [Theory]
    [InlineData("cantogen/cantogen-tts/sum", "X-Credits-Charged", "13")]
    [InlineData("inferenceportai/tts", "X-Payg-Credits-Charged", "0.01")]
    public async Task Native_speech_only_forwards_verified_billing_headers(string model, string name, string value)
    {
        await using var host = await Start(_ =>
        {
            var reply = Bytes("audio/mpeg");
            reply.Headers.Add(name, value);
            reply.Headers.Add("X-Private", "secret");
            return reply;
        });
        using var response = await host.PostAsync("/v1/audio/speech", $$"""{"model":"{{model}}","input":"test"}""", Port, Canto);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(value, Assert.Single(response.Headers.GetValues(name)));
        Assert.False(response.Headers.Contains("X-Private"));
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Discovery_uses_output_modalities_audio_capabilities_and_public_presets_only()
    {
        await using var host = await Start(r => r.Path == "/v1/voices"
            ? Json("""{"voices":[{"slug":"sum","name":"心妍"},{"slug":"sum"},{"slug":"../bad"}]}""") : throw new InvalidOperationException(r.Path));
        using var response = await host.GetAsync("/v1/models", Port, Canto, S2);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode Row(string id) => Assert.Single(rows, row => (string?)row!["id"] == id)!;
        Assert.Equal("language", (string?)Row("inferenceportai/lightning")["type"]);
        Assert.Equal("decision", (string?)Row("inferenceportai/vendor/new")["type"]);
        Assert.Equal("decision", (string?)Row("inferenceportai/microsoft/decision-1")["type"]);
        Assert.Equal("image", (string?)Row("inferenceportai/paint")["type"]);
        Assert.Equal("speech", (string?)Row("inferenceportai/tts")["type"]);
        Assert.Equal("transcription", (string?)Row("inferenceportai/asr")["type"]);
        Assert.Equal("voice", (string?)Row("cantogen/cantogen-tts/sum")["tags"]![0]);
        Assert.Equal("speech", (string?)Row("cantogen/cantogen-tts")["type"]);
        Assert.Equal("transcription", (string?)Row("cantogen/cantogen-asr")["type"]);
        Assert.Equal("transcription", (string?)Row("s2speech/transcribe")["type"]);
        Assert.Single(rows, row => row!["id"]!.ToString().StartsWith("s2speech/"));
        Assert.DoesNotContain(rows, row => (string?)row!["id"] is "inferenceportai/live" or "inferenceportai/unsupported" or "inferenceportai/mesh");
        Assert.Equal(2, host.Requests.Count);
        Assert.False(host.Requests.Single(r => r.Host == "api.canto-gen.com").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Port.Item2, host.Requests.Single(r => r.Host == "api.inferenceport.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    public async Task Port_preserves_native_text_protocol(string path, bool stream)
    {
        await using var host = await Start(Reply);
        var input = path == "/v1/responses" ? """{"input":"Hello","store":false}""" : """{"messages":[{"role":"user","content":"Hello"}],"max_tokens":32}""";
        var body = JsonNode.Parse(input)!;
        body["model"] = "inferenceportai/lightning";
        body["stream"] = stream;
        using var response = await host.PostAsync(path, body.ToJsonString(), Port);
        await Success(response);
        var sent = Assert.Single(host.Requests, r => r.Path != "/v1/models");
        Assert.Equal(("api.inferenceport.ai", path, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal("lightning", (string?)sent.Body!["model"]);
        Assert.Equal("Bearer " + Port.Item2, sent.Headers["Authorization"]);
    }

    [Fact]
    public async Task Payg_stream_trailer_is_metering_not_an_extra_choice()
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StringContent("""
            data: {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"lightning","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}

            event: payg-usage
            data: {"payg_input_tokens":5,"payg_output_tokens":1,"payg_total_tokens":6,"payg_credits_charged":0.0012}

            data: [DONE]
            """, System.Text.Encoding.UTF8, "text/event-stream") });
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"inferenceportai/lightning","messages":[{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true}}""", Port);
        var wire = await Success(response);
        Assert.Contains("payg_credits_charged", wire);
        Assert.Contains("\"total_tokens\":6", wire);
        Assert.Contains("[DONE]", wire);
    }

    [Fact]
    public async Task System_one_preserves_slashes_native_errors_and_actual_charge()
    {
        await using var host = await Start(_ => Json("""{"model":"microsoft/decision-1","answers":{"flag":{"type":"noul","noul":0.85},"other":{"error":"incomplete"}},"usage":{"input_tokens":15,"payg_credits_charged":0.0001}}"""));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"inferenceportai/microsoft/decision-1","state":[{"type":"text","text":"evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Present?"},"other":{"type":"boolean","instructions":"Missing?"}}}
            """, Port);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/systemone", sent.Path);
        Assert.Equal("microsoft/decision-1", (string?)sent.Body!["model"]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["flag"]!["type"]);
        Assert.Equal(0.85, (double?)result["answers"]!["flag"]!["probability"]);
        Assert.Equal("incomplete", (string?)result["providerMetadata"]!["inferenceportai"]!["answers"]!["other"]!["error"]);
        Assert.Equal(0.0001m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Embeddings_use_verified_header_when_body_omits_charge()
    {
        await using var host = await Start(_ =>
        {
            var reply = Json("""{"object":"list","model":"text-embedding-3-small","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}""");
            reply.Headers.Add("X-Payg-Credits-Charged", "0.0001");
            return reply;
        });
        using var response = await host.PostAsync("/api/embeddings", """{"model":"inferenceportai/text-embedding-3-small","values":["cat"]}""", Port);
        var result = await Read(response);
        Assert.Equal("/v1/embeddings", Assert.Single(host.Requests).Path);
        Assert.Equal(0.0001m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Image_generation_keeps_native_mime_and_billing()
    {
        await using var host = await Start(_ => Json("""{"created":1,"data":[{"b64_json":"AQID","mime_type":"image/jpeg"}],"usage":{"payg_credits_charged":0.02,"image_count":1}}"""));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"inferenceportai/paint","prompt":"night","mode":"realistic"}""", Port);
        var data = await Read(response);
        Assert.Equal("jpeg", (string?)data["output_format"]);
        Assert.Equal(0.02m, (decimal?)data["providerMetadata"]!["inferenceportai"]!["usage"]!["payg_credits_charged"]);
        Assert.Equal("realistic", (string?)Assert.Single(host.Requests, r => r.Path == "/v1/images/generations").Body!["mode"]);
    }

    [Fact]
    public async Task Port_multipart_edits_send_the_image_with_the_native_model()
    {
        await using var host = await Start(_ => Json("""{"created":1,"data":[{"b64_json":"AQID","mime_type":"image/png"}]}"""));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("inferenceportai/paint"), "model");
        form.Add(new StringContent("night"), "prompt");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "frame.png");
        using var response = await host.PostFormAsync("/v1/images/edits", form, Port);
        Assert.Contains("AQID", await Success(response));
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/images/edits");
        Assert.Contains("image/png", sent.RawBody);
        Assert.Contains("paint", sent.RawBody);
        Assert.DoesNotContain("inferenceportai/", sent.RawBody);
    }

    [Theory]
    [InlineData("tts", "/v1/audio/speech", "input")]
    [InlineData("rain", "/v1/audio/generations", "prompt")]
    public async Task Port_audio_uses_capability_not_name_and_keeps_header_billing(string model, string path, string field)
    {
        await using var host = await Start(_ =>
        {
            var reply = Bytes("audio/mpeg");
            reply.Headers.Add("X-Payg-Credits-Charged", "0.10");
            reply.Headers.Add("X-Payg-Units", "10");
            reply.Headers.Add("X-Payg-Unit-Label", "seconds");
            return reply;
        });
        using var response = await host.PostAsync("/api/speech", $$"""{"model":"inferenceportai/{{model}}","text":"rain"}""", Port);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests, r => r.Path != "/v1/models");
        Assert.Equal(path, sent.Path);
        Assert.Equal("rain", (string?)sent.Body![field]);
        if (field == "prompt") Assert.Null(sent.Body["model"]);
        Assert.Equal(0.1m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("seconds", (string?)result["providerMetadata"]!["inferenceportai"]!["usage"]!["payg_unit_label"]);
    }

    [Theory]
    [InlineData("inferenceportai/asr", "/v1/audio/transcriptions")]
    [InlineData("s2speech/transcribe", "/v1/transcribe")]
    [InlineData("cantogen/cantogen-asr", "/v1/asr/transcribe")]
    public async Task Audio_chat_dispatches_file_instead_of_text(string model, string path)
    {
        await using var host = await Start(_ => Json("""{"text":"Xin","duration":1.2,"words":[{"word":"Xin","start":0.1,"end":0.5,"confidence":0.92}]}"""));
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Port, S2, Canto);
        Assert.Contains("Xin", await Success(response));
        var sent = Assert.Single(host.Requests, r => r.Path != "/v1/models");
        Assert.Equal(path, sent.Path);
        Assert.Contains("multipart/form-data", sent.ContentType);
    }

    [Fact]
    public async Task Port_transcription_preserves_actual_zero_despite_a_different_header()
    {
        await using var host = await Start(_ =>
        {
            var reply = Json("""{"text":"ok","usage":{"payg_credits_charged":0,"seconds":1}}""");
            reply.Headers.Add("X-Payg-Credits-Charged", "0.02");
            return reply;
        });
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"inferenceportai/asr","audio":"AQID","mediaType":"audio/wav"}""", Port);
        var result = await Read(response);
        Assert.Equal(0m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(1, (int?)result["providerMetadata"]!["inferenceportai"]!["usage"]!["seconds"]);
        Assert.Contains("asr", Assert.Single(host.Requests).RawBody);
    }

    [Fact]
    public async Task Canto_busy_sync_request_never_creates_a_second_job()
    {
        await using var host = await Start(_ => Json("""{"error":"pool_cold"}""", HttpStatusCode.ServiceUnavailable));
        using var response = await host.PostAsync("/api/speech", """{"model":"cantogen/cantogen-tts/sum","text":"hello"}""", Canto);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal("/v1/audio/speech", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Video_polls_and_follows_303_without_forwarding_credentials_or_a_pending_turn()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => Json("""{"id":"vid_1","status":"pending"}""", HttpStatusCode.Created),
            "/v1/videos/vid_1" => Json("""{"id":"vid_1","status":"completed","usage":{"payg_credits_charged":0.3}}"""),
            "/v1/videos/vid_1/content" => new(HttpStatusCode.SeeOther) { Headers = { Location = new("https://cdn.example/movie.mp4?sig=private") } },
            _ when r.Host == "cdn.example" => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"inferenceportai/wan-fast","stream":true,"messages":[{"role":"user","content":"night"}]}""", Port);
        var wire = await Success(response);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("submitted", wire);
        Assert.DoesNotContain("sig=private", wire);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example").Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task S2_chat_uses_the_caller_model_without_discovery()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"s2speech/customer/model","messages":[{"role":"user","content":"Hello"}]}""", S2);
        await Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("s2speech.com", "/v1/chat/completions", "customer/model"), (sent.Host, sent.Path, (string?)sent.Body!["model"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S2_upload_preserves_word_confidence_and_never_sends_routing_alias(bool sdk)
    {
        await using var host = await Start(_ => Json("""{"text":"Xin","language":"vi","duration":12.4,"words":[{"word":"Xin","start":0.12,"end":0.28,"confidence":0.991}]}"""));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("s2speech/transcribe"), "model");
        form.Add(new ByteArrayContent([1,2,3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var response = sdk ? await host.PostAsync("/api/transcriptions", """{"model":"s2speech/transcribe","audio":"AQID","mediaType":"audio/wav"}""", S2)
            : await host.PostFormAsync("/v1/audio/transcriptions", form, S2);
        var body = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("s2speech.com", "/v1/transcribe", "Bearer " + S2.Item2), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Contains("timestamps", sent.RawBody);
        Assert.Contains("true", sent.RawBody);
        Assert.Contains("vi", sent.RawBody);
        Assert.DoesNotContain("model", sent.RawBody);
        Assert.Equal(0.12, (double?)body["words"]![0]![sdk ? "startSecond" : "start"]);
        var native = sdk ? body["providerMetadata"]!["s2speech"]! : body;
        Assert.Equal(0.991, (double?)native["words"]![0]!["confidence"]);
        Assert.Equal(12.4, (double?)native["duration"]);
    }

    [Fact]
    public async Task Canto_design_uses_sync_text_and_reports_credits_not_dollars()
    {
        await using var host = await Start(_ => { var reply = Bytes("audio/mpeg"); reply.Headers.Add("X-Credits-Charged", "13"); return reply; });
        using var response = await host.PostAsync("/api/speech", """{"model":"cantogen/cantogen-tts","text":"Hello","instructions":"bright","providerOptions":{"cantogen":{"design":{"gender":"female","age":"adult"}}}}""", Canto);
        var body = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/speech", sent.Path);
        Assert.Equal("Hello", (string?)sent.Body!["text"]);
        Assert.Equal("bright", (string?)sent.Body["instruction"]);
        Assert.Null(sent.Body["input"]);
        Assert.Null(sent.Body["voice"]);
        Assert.Equal(13, (int?)body["providerMetadata"]!["cantogen"]!["credits_charged"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Canto_jobs_deliver_audio_and_subtitles_not_signed_links()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/jobs" => Json("""{"job_id":"abc","status":"queued","poll_url":"https://invalid.example"}""", HttpStatusCode.Accepted),
            "/v1/audio/jobs/abc" => Json("""{"status":"completed","audio_url":"https://cdn.example/file?sig=private","srt":"hello"}"""),
            _ when r.Host == "cdn.example" => Bytes("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/speech", SpeechJob, Canto);
        var wire = await Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("sig=private", wire);
        Assert.Equal("sum", (string?)host.Requests.First().Body!["voice"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canto_file_ASR_keeps_silence_vocabulary_and_HKD(bool asyncJob)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/asr/jobs" => Json("""{"status":"queued","id":"asr1"}""", HttpStatusCode.Accepted),
            "/v1/asr/transcribe" or "/v1/asr/transcriptions/asr1" => Json("""{"status":"completed","text":"","duration_seconds":12.5,"charged_hkd":0.0035}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", asyncJob ? AsrJob : AsrJob.Replace("true", "false"), Canto);
        var body = await Read(response);
        Assert.Equal("", (string?)body["text"]);
        Assert.Equal(0.0035m, (decimal?)body["providerMetadata"]!["cantogen"]!["charged_hkd"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(asyncJob ? 2 : 1, host.Requests.Count);
        Assert.Contains("cantogen-asr", host.Requests.First().RawBody);
        Assert.Contains("[]", host.Requests.First().RawBody);
        Assert.DoesNotContain("async", host.Requests.First().RawBody);
    }

    [Theory]
    [InlineData("failed", HttpStatusCode.BadGateway)]
    [InlineData("processing", HttpStatusCode.GatewayTimeout)]
    public async Task Jobs_stop_on_failure_or_timeout_without_resubmitting(string status, HttpStatusCode expected)
    {
        await using var host = await Start(r => r.Path == "/v1/asr/jobs" ? Json("""{"status":"queued","id":"one"}""", HttpStatusCode.Accepted)
            : Json($$"""{"status":"{{status}}"}"""));
        using var response = await host.PostAsync("/api/transcriptions", AsrJob, Canto);
        Assert.Equal(expected, response.StatusCode);
        Assert.Single(host.Requests, r => r.Path == "/v1/asr/jobs");
        Assert.InRange(host.Requests.Count, 2, 151);
    }

    [Fact]
    public async Task Cancellation_during_wait_does_not_poll_or_resubmit()
    {
        var clock = new Clock(true);
        await using var host = await Start(_ => Json("""{"job_id":"abc","status":"queued"}""", HttpStatusCode.Accepted), clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/speech") { Content = JsonContent.Create(JsonNode.Parse(SpeechJob)) };
        request.Headers.Add(Canto.Item1, Canto.Item2);
        using var cancel = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancel.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/api/speech", """{"model":"cantogen/cantogen-tts","text":"hi","providerOptions":{"cantogen":{"clone":{"reference_audio":"AQID"}}}}""")]
    [InlineData("/api/speech", """{"model":"s2speech/speech","text":"hi"}""")]
    [InlineData("/api/transcriptions", """{"model":"s2speech/transcribe","audio":"AQID","mediaType":"audio/wav","providerOptions":{"s2speech":{"audio_url":"https://invalid.example"}}}""")]
    public async Task Unsupported_operations_never_leave_the_gateway(string path, string body)
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var response = await host.PostAsync(path, body, Canto, S2);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }
}
