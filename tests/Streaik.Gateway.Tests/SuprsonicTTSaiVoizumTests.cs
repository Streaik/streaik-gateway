using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class SuprsonicTTSaiVoizumTests
{
    private static readonly (string, string) Supr = ("X-Suprsonic-Key", "omk_fixture");
    private static readonly (string, string) Tts = ("X-TTSai-Key", "sk-tts-fixture");
    private static readonly (string, string) Voiz = ("X-Voizum-Key", "sk_voizum_fixture");
    private const string Stt = """{"model":"suprsonic/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"suprsonic":{"language":"nl"}}}""";
    private const string Speech = """{"model":"ttsai/kokoro/af_bella","text":"Hello","outputFormat":"ogg","instructions":"Slow","language":"en","providerOptions":{"ttsai":{"pronunciations":{"GIF":"jiff"}}}}""";
    private const string Transcript = """{"text":"Hello","language":"en","duration":1.25,"segments":[{"text":"Hello","start":0.1,"end":1.1,"speaker":"SPEAKER_00","words":[{"word":"Hello","start":0.2,"end":1}]}]}""";

    private sealed class Clock(bool pause = false) : TimeProvider
    {
        internal readonly List<TimeSpan> Delays = [];
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            Waiting.TrySetResult();
            return base.CreateTimer(callback, state, pause ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, Clock? clock = null)
        => StartAsync(handler, configure: services =>
        {
            services.AddSuprsonic().AddTTSai().AddVoizum();
            services.AddSingleton<TimeProvider>(clock ?? new Clock());
        }, additionalHttpClients: ["suprsonic", "ttsai", "ttsai-assets", "voizum", "voizum-assets"]);

    private static HttpResponseMessage Bytes(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    private static HttpResponseMessage Redirect() => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://cdn.example/download?sig=private") } };
    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var wire = await Success(response);
        Assert.DoesNotContain("\"cost\":", wire);
        Assert.DoesNotContain("sig=private", wire);
        return JsonNode.Parse(wire)!;
    }

    private static void NoSecrets(UpstreamRequest asset)
    {
        Assert.Equal("cdn.example", asset.Host);
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.False(asset.Headers.ContainsKey("X-Api-Key"));
        Assert.False(asset.Headers.ContainsKey("Idempotency-Key"));
    }

    [Fact]
    public async Task Discovery_uses_catalog_and_only_native_model_and_voice_lists()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models/" => Json("""{"models":[{"id":"kokoro","type":"tts"},{"id":"kokoro","type":"tts"},{"id":"whisper","type":"stt"},{"id":"clone","type":"cloning"}]}"""),
            "/v1/voices/" => Json("""{"voices":[{"id":"af_bella","model":"kokoro","name":"Bella","language":"en"},{"id":"af_bella","model":"kokoro"},{"id":"other","model":"clone"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Supr, Tts, Voiz);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(rows, r => (string?)r!["id"] == id)!;
        Assert.Equal("image", (string?)Model("suprsonic/images")["type"]);
        Assert.Equal("transcription", (string?)Model("suprsonic/stt")["type"]);
        Assert.Equal("speech", (string?)Model("suprsonic/tts")["type"]);
        Assert.Equal(3, rows.Count(r => r!["id"]!.ToString().StartsWith("suprsonic/", StringComparison.Ordinal)));
        Assert.Equal(5, rows.Count(r => r!["id"]!.ToString().StartsWith("voizum/", StringComparison.Ordinal)));
        Assert.Equal("voice", (string?)Model("ttsai/kokoro/af_bella")["tags"]![0]);
        Assert.Equal("speech", (string?)Model("ttsai/kokoro")["type"]);
        foreach (var id in new[] { "whisper", "faster-whisper", "sensevoice" }) Assert.Equal("transcription", (string?)Model("ttsai/" + id)["type"]);
        Assert.DoesNotContain(rows, r => r!["id"]!.ToString().StartsWith("ttsai/clone", StringComparison.Ordinal));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal(("api.tts.ai", "Bearer " + Tts.Item2), (r.Host, r.Headers["Authorization"])));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task Image_uses_native_shape_and_response_type(string format)
    {
        await using var host = await Start(_ => Json("""{"success":true,"data":{"b64_json":"AQID","content_type":"image/FORMAT"},"metadata":{"request_id":"req1"},"credits_used":2}""".Replace("FORMAT", format)));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"suprsonic/images","prompt":"desk","size":"1024x576"}""", Supr);
        var data = await Read(response);
        Assert.Equal(format, (string?)data["output_format"]);
        Assert.Equal("AQID", (string?)data["data"]![0]!["b64_json"]);
        Assert.Equal(2, (int?)data["providerMetadata"]!["suprsonic"]!["credits_used"]);
        var r = Assert.Single(host.Requests);
        Assert.Equal(("suprsonic.ai", "/v1/images/generate", "Bearer " + Supr.Item2), (r.Host, r.Path, r.Headers["Authorization"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"prompt":"desk","image_size":"1K","aspect_ratio":"16:9"}"""), r.Body));
    }

    [Fact]
    public async Task Linear16_is_raw_pcm_not_wav()
    {
        await using var host = await Start(_ => Json("""{"success":true,"data":{"format":"linear16","audio_base64":"AQI=","sample_rate":16000},"credits_used":2}"""));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"suprsonic/tts","input":"Hi","voice":"aura-2-thalia-en","response_format":"pcm","sample_rate":16000,"provider":"auto"}""", Supr);
        Assert.Equal("audio/pcm", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2 }, await response.Content.ReadAsByteArrayAsync());
        var r = Assert.Single(host.Requests);
        Assert.Equal("/v1/speech/synthesize", r.Path);
        Assert.Equal("aura-2-thalia-en", (string?)r.Body!["voice_model"]);
        Assert.Equal(16000, (int?)r.Body["sample_rate"]);
        Assert.Equal("linear16", (string?)r.Body["encoding"]);
    }

    [Fact]
    public async Task Short_stt_resumes_same_post_and_returns_only_final_words_and_credits()
    {
        var clock = new Clock();
        await using var host = await Start(r => r.Body!["source_job_id"] == null
            ? Json("""{"success":true,"data":{"status":"processing","source_job_id":"job_a","retry_after_seconds":5},"credits_used":0}""")
            : Json("""{"success":true,"data":{"transcript":"Ja!","duration_seconds":1.2,"language":"nl","words":[{"word":"ja","punctuated_word":"Ja!","start":0.1,"end":0.6,"confidence":0.98}]},"credits_used":2}"""), clock);
        using var response = await host.PostAsync("/api/transcriptions", Stt, Supr);
        var data = await Read(response);
        Assert.Equal("Ja!", (string?)data["words"]![0]!["text"]);
        Assert.Equal(0.1, (double?)data["words"]![0]!["startSecond"]);
        Assert.Equal(0.98, (double?)data["providerMetadata"]!["suprsonic"]!["data"]!["words"]![0]!["confidence"]);
        Assert.Equal(2, (int?)data["usage"]!["credits_used"]);
        Assert.DoesNotContain("job_a", data.ToJsonString());
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(clock.Delays));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal(("POST", "/v1/speech/transcribe"), (r.Method, r.Path));
            Assert.Equal("AQID", (string?)r.Body!["audio_base64"]);
            Assert.Equal("nl", (string?)r.Body["language"]);
            Assert.Null(r.Body["audio_url"]);
        });
        Assert.Equal("job_a", (string?)host.Requests.Last().Body!["source_job_id"]);
    }

    [Theory]
    [InlineData("""{"success":false,"error":{"detail":"bad audio"},"credits_used":0}""")]
    [InlineData("""{"success":true,"data":{"status":"failed","transcript":"partial"}}""")]
    [InlineData("""{"success":true,"data":{"words":[]}}""")]
    public async Task Short_stt_does_not_accept_errors_or_incomplete_responses(string upstream)
    {
        await using var host = await Start(_ => Json(upstream));
        using var response = await host.PostAsync("/api/transcriptions", Stt, Supr);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain("partial", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("suprsonic/stt")]
    [InlineData("suprsonic/transcribe")]
    [InlineData("ttsai/whisper")]
    [InlineData("voizum/subtitles")]
    public async Task Transcription_urls_never_reach_upstream(string model)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/api/transcriptions", $$"""{"model":"{{model}}","audio":"https://example.com/audio.wav","mediaType":"audio/wav"}""", Supr, Tts, Voiz);
        Assert.False(response.IsSuccessStatusCode);
        using var native = await host.PostAsync("/v1/audio/transcriptions", $$"""{"model":"{{model}}","audio_url":"https://example.com/a.mp3"}""", Supr, Tts, Voiz);
        Assert.False(native.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TTSai_direct_and_queued_speech_preserve_options_and_usage(bool queued)
    {
        var polls = 0;
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/tts/" && !queued)
            {
                var response = Bytes("audio/ogg");
                response.Headers.Add("X-Credits-Used", "11");
                return response;
            }
            return r.Path switch
            {
                "/v1/tts/" => Json("""{"uuid":"abc","job_id":"different","status":"queued","credits_used":11}"""),
                "/v1/speech/results/?uuid=abc" when polls++ == 0 => Json("""{"status":"processing"}"""),
                "/v1/speech/results/?uuid=abc" => Json("""{"status":"completed","result_url":"https://cdn.example/download?sig=private"}"""),
                "/download?sig=private" => Bytes("audio/ogg"),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        using var response = await host.PostAsync("/api/speech", Speech, Tts);
        var data = await Read(response);
        Assert.Equal(11, (int?)data["usage"]!["credits_used"]);
        Assert.Contains("AQID", data.ToJsonString());
        var body = Assert.Single(host.Requests, r => r.Method == "POST").Body!;
        Assert.Equal("kokoro", (string?)body["model"]);
        Assert.Equal("af_bella", (string?)body["voice"]);
        Assert.Equal("ogg", (string?)body["format"]);
        Assert.Equal("Slow", (string?)body["instructions"]);
        Assert.Equal("jiff", (string?)body["pronunciations"]!["GIF"]);
        Assert.Equal(queued ? 2 : 0, polls);
        if (queued) NoSecrets(host.Requests.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Multipart_transcription_keeps_speaker_and_word_timings(bool sdk)
    {
        await using var host = await Start(_ => Json(Transcript));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("ttsai/faster-whisper"), "model");
        form.Add(new StringContent("true"), "diarize");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "clip.wav");
        using var response = sdk ? await host.PostAsync("/api/transcriptions", """{"model":"ttsai/faster-whisper","audio":"AQID","mediaType":"audio/wav","timestampGranularities":["word"],"providerOptions":{"ttsai":{"diarize":true}}}""", Tts)
            : await host.PostFormAsync("/v1/audio/transcriptions", form, Tts);
        var data = await Read(response);
        Assert.Equal("SPEAKER_00", (string?)(sdk ? data["providerMetadata"]!["ttsai"]! : data)["segments"]![0]!["speaker"]);
        Assert.Equal(0.2, (double?)data["words"]![0]![sdk ? "startSecond" : "start"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/stt/", sent.Path);
        Assert.Contains("multipart/form-data", sent.ContentType);
        Assert.Contains("diarize", sent.RawBody);
        Assert.Contains("timestamps", sent.RawBody);
        Assert.Contains("faster-whisper", sent.RawBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Speech_and_dialogue_use_existing_voices_and_private_redirect(bool dialogue)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/tts" or "/api/v1/tts/dialogue" => Json("""{"job_id":"j1","status":"queued","credits_charged":100}""", HttpStatusCode.Accepted),
            "/api/v1/tts/j1" => Json("""{"status":"done","duration_seg":2,"timestamps_url":"/api/v1/tts/j1/timestamps"}"""),
            "/api/v1/tts/j1/timestamps" => Json("""{"words":[{"start":0,"end":1,"text":"Hi"}]}"""),
            "/api/v1/tts/j1/audio" => Redirect(),
            "/download?sig=private" => Bytes("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/speech", dialogue
            ? """{"model":"voizum/dialogue","text":"Hi Bye","providerOptions":{"voizum":{"turns":[{"voice_id":"a","text":"Hi"},{"voice_id":"b","text":"Bye"}]}}}"""
            : """{"model":"voizum/tts","text":"Hi","voice":"a","providerOptions":{"voizum":{"tone":"alegre"}}}""", Voiz);
        var result = await Read(response);
        Assert.Equal(100, (int?)result["usage"]!["credits_charged"]);
        Assert.Equal("Hi", (string?)result["providerMetadata"]!["voizum"]!["timestamps"]!["words"]![0]!["text"]);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(dialogue ? "/api/v1/tts/dialogue" : "/api/v1/tts", sent.Path);
        if (dialogue) { Assert.Null(sent.Body!["text"]); Assert.Equal(2, sent.Body["turns"]!.AsArray().Count); }
        else Assert.Equal("a", (string?)sent.Body!["voice_id"]);
        Assert.All(host.Requests.Where(r => r.Host == "voizum.com"), r => Assert.Equal("Bearer " + Voiz.Item2, r.Headers["Authorization"]));
        NoSecrets(Assert.Single(host.Requests, r => r.Host != "voizum.com"));
    }

    [Fact]
    public async Task Subtitle_file_is_read_as_json_only_after_done()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/subtitles" => Json("""{"id":"s1","status":"queued","free_seconds_used":3}"""),
            "/api/v1/subtitles/s1" => Json("""{"id":"s1","status":"done","duration_seconds":3.1,"credits_charged":0}"""),
            "/api/v1/subtitles/s1/file?format=json" => Json("""{"language":"nl","segments":[{"text":"Ja.","start":0.1,"end":1,"words":[{"word":"Ja","start":0.2,"end":0.7}]},{"text":"Nee.","start":1.5,"end":3}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"voizum/subtitles","audio":"AQID","mediaType":"video/mp4","providerOptions":{"voizum":{"language":"nl","line_length":"short"}}}""", Voiz);
        var data = await Read(response);
        Assert.Equal("Ja. Nee.", (string?)data["text"]);
        Assert.Equal(3.1, (double?)data["durationInSeconds"]);
        Assert.Equal(1.5, (double?)data["segments"]![1]!["startSecond"]);
        Assert.Equal(0.7, (double?)data["words"]![0]!["endSecond"]);
        Assert.Equal(3, (int?)data["usage"]!["free_seconds_used"]);
        Assert.Contains("video/mp4", host.Requests.First().RawBody);
        Assert.Contains("line_length", host.Requests.First().RawBody);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("image")]
    [InlineData("url")]
    [InlineData("avatar")]
    public async Task Video_operation_keeps_api_credentials_off_the_asset_host(string kind)
    {
        var avatar = kind == "avatar";
        var path = avatar ? "/api/v3/videos" : "/api/v1/clips";
        var polls = 0;
        await using var host = await Start(r =>
        {
            if (r.Path == path || r.Path == path + "/v123" && polls++ == 0) return Json(avatar
                ? """{"data":{"id":"v123","status":"pending"}}""" : """{"clip_id":"v123","status":"queued"}""");
            if (r.Path == path + "/v123") return Json(avatar
                ? """{"data":{"id":"v123","status":"completed","credits":1500,"background":"transparent"}}"""
                : """{"clip_id":"v123","status":"done","credits_charged":1500}""");
            if (r.Path == path + "/v123/video") return Redirect();
            return Bytes("application/octet-stream");
        });
        var body = new JsonObject { ["model"] = avatar ? "voizum/avatar-video" : "voizum/ai-video", ["prompt"] = "Hello", ["aspectRatio"] = "9:16" };
        if (avatar) body["providerOptions"] = JsonNode.Parse("""{"voizum":{"avatar_id":"a1","voice_id":"my_voice","background":"transparent"}}""");
        else body["duration"] = 6;
        if (kind == "image") body["image"] = JsonNode.Parse("""{"type":"file","mediaType":"image/png","data":"AQID"}""");
        if (kind == "url") body["image"] = JsonNode.Parse("""{"type":"url","url":"https://media.example/start.jpg"}""");
        using var submit = await host.PostAsync("/api/videos", body.ToJsonString(), Voiz, ("Idempotency-Key", "clip-key"));
        var operation = (string)(await Read(submit))["operation"]!;
        var first = Assert.Single(host.Requests);
        Assert.Equal(path, first.Path);
        Assert.Equal("clip-key", first.Headers["Idempotency-Key"]);
        if (kind == "image") Assert.Contains("image/png", first.RawBody);
        else if (avatar) Assert.Equal("Hello", (string?)first.Body!["script"]);
        else { Assert.Equal(6, (int?)first.Body!["seconds"]); Assert.Equal(kind == "url", first.Body["image_url"] != null); }
        using var pending = await host.GetAsync("/api/videos/" + operation, Voiz);
        Assert.Equal("pending", (string?)(await Read(pending))["status"]);
        using var done = await host.GetAsync("/api/videos/" + operation, Voiz);
        var result = await Read(done);
        Assert.Equal(avatar ? "video/webm" : "video/mp4", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(1500, (int?)result["providerMetadata"]!["voizum"]![avatar ? "credits" : "credits_charged"]);
        Assert.All(host.Requests.Take(4), r =>
        {
            Assert.Equal(avatar ? Voiz.Item2 : "Bearer " + Voiz.Item2, r.Headers[avatar ? "X-Api-Key" : "Authorization"]);
            Assert.False(r.Headers.ContainsKey(avatar ? "Authorization" : "X-Api-Key"));
        });
        NoSecrets(host.Requests.Last());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("processing")]
    [InlineData("unexpected")]
    [InlineData("completed")]
    public async Task Failed_malformed_untrusted_or_stalled_jobs_never_resubmit(string status)
    {
        var clock = new Clock();
        await using var host = await Start(r => r.Method == "POST" ? Json("""{"uuid":"a","status":"queued"}""")
            : Json($$"""{"status":"{{status}}","result_url":"http://127.0.0.1/private"}"""), clock);
        using var response = await host.PostAsync("/api/speech", Speech, Tts);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.All(host.Requests, r => Assert.Equal("api.tts.ai", r.Host));
        Assert.Equal(status == "processing" ? 150 : 1, clock.Delays.Count);
    }

    [Fact]
    public async Task Image_sdk_keeps_native_aspect_ratio_and_size()
    {
        await using var host = await Start(_ => Json("""{"success":true,"data":{"b64_json":"AQID","content_type":"image/jpeg"},"credits_used":3}"""));
        using var response = await host.PostAsync("/api/images", """{"model":"suprsonic/images","prompt":"desk","aspectRatio":"1:1","providerOptions":{"suprsonic":{"aspect_ratio":"9:16","image_size":"2K"}}}""", Supr);
        var result = await Read(response);
        Assert.Equal(3, (int?)result["providerMetadata"]!["suprsonic"]!["credits_used"]);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal("9:16", (string?)body["aspect_ratio"]);
        Assert.Equal("2K", (string?)body["image_size"]);
    }

    [Theory]
    [InlineData("/api/chat", """{"messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"Hello"}]}]}""")]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"Hello"}]}""")]
    [InlineData("/v1/responses", """{"input":"Hello"}""")]
    [InlineData("/v1/messages", """{"max_tokens":100,"messages":[{"role":"user","content":"Hello"}]}""")]
    public async Task Speech_routes_through_shared_chat_adapters(string path, string json)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/speech/synthesize" => Json("""{"success":true,"data":{"audio_base64":"AQID","format":"mp3","bit_rate":48000},"credits_used":2}"""),
            "/v1/tts/" => Bytes("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var body = JsonNode.Parse(json)!;
        foreach (var (model, key) in new[] { ("suprsonic/tts", Supr), ("ttsai/kokoro/af_bella", Tts) })
        {
            body["model"] = model;
            using var response = await host.PostAsync(path, body.ToJsonString(), key);
            var wire = await Success(response);
            Assert.Contains("AQID", wire);
            Assert.DoesNotContain("\"cost\":", wire);
            if (path == "/api/chat") Assert.Contains("synthesize_speech", wire);
        }
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/chat", """{"messages":[{"role":"user","id":"u","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}""")]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}""")]
    [InlineData("/v1/responses", """{"input":[{"role":"user","type":"message","content":[{"type":"input_file","filename":"clip.wav","file_data":"data:audio/wav;base64,AQID"}]}]}""")]
    [InlineData("/v1/messages", """{"max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"audio/wav","data":"AQID"}}]}]}""")]
    public async Task Transcription_chat_never_dispatches_to_image_speech_or_video(string path, string json)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/speech/transcribe" => Json("""{"success":true,"data":{"transcript":"Hello"},"credits_used":2}"""),
            "/v1/stt/" => Json(Transcript),
            "/api/v1/subtitles" => Json("""{"id":"s1","status":"done"}"""),
            "/api/v1/subtitles/s1/file?format=json" => Json(Transcript),
            _ => throw new InvalidOperationException(r.Path)
        });
        var body = JsonNode.Parse(json)!;
        foreach (var (model, key) in new[] { ("suprsonic/stt", Supr), ("ttsai/whisper", Tts), ("voizum/subtitles", Voiz) })
        {
            body["model"] = model;
            using var response = await host.PostAsync(path, body.ToJsonString(), key);
            var wire = await Success(response);
            Assert.Contains("Hello", wire);
            if (path == "/api/chat") Assert.Contains("transcribe_audio", wire);
        }
    }

    [Fact]
    public async Task Video_chat_uses_existing_operation_adapter()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/clips" => Json("""{"clip_id":"c1","status":"queued"}"""),
            "/api/v1/clips/c1" => Json("""{"clip_id":"c1","status":"done","credits_charged":1500}"""),
            "/api/v1/clips/c1/video" => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """{"model":"voizum/ai-video","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Waterfall"}]}]}""", Voiz);
        var wire = await Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("video/mp4", wire);
        Assert.Contains("AQID", wire);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("failed")]
    public async Task Avatar_audio_id_needs_no_placeholder_prompt_and_terminal_failures_do_not_download(string status)
    {
        await using var host = await Start(r => r.Method == "POST" ? Json("""{"data":{"id":"a1","status":"pending"}}""")
            : Json("""{"data":{"id":"a1","status":"STATE","credits":0}}""".Replace("STATE", status)));
        using var response = await host.PostAsync("/api/videos", """{"model":"voizum/avatar-video","providerOptions":{"voizum":{"avatar_id":"actor","audio_id":"speech1"}}}""", Voiz);
        var operation = (string)(await Read(response))["operation"]!;
        Assert.Null(Assert.Single(host.Requests).Body!["script"]);
        using var lookup = await host.GetAsync("/api/videos/" + operation, Voiz);
        Assert.Equal("error", (string?)(await Read(lookup))["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/videos", """{"model":"voizum/avatar-video","prompt":"test","providerOptions":{"voizum":{"avatar_id":"a","audio_id":"speech","voice_id":"b","script":"test"}}}""")]
    [InlineData("/api/videos", """{"model":"voizum/ai-video","prompt":"test","duration":3}""")]
    [InlineData("/api/speech", """{"model":"voizum/dialogue","text":"test"}""")]
    [InlineData("/api/speech", """{"model":"ttsai/kokoro","text":"test"}""")]
    [InlineData("/api/transcriptions", """{"model":"suprsonic/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"suprsonic":{"audio_url":"https://example.com/a.mp3"}}}""")]
    [InlineData("/api/transcriptions", """{"model":"suprsonic/transcribe","audio":"AQID","mediaType":"audio/wav"}""")]
    public async Task Invalid_media_combinations_are_rejected_before_billing(string path, string json)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync(path, json, Voiz, Tts, Supr);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Subtitle_poll_obeys_retry_after_and_stops_on_error()
    {
        var clock = new Clock();
        var polls = 0;
        await using var host = await Start(r =>
        {
            if (r.Method == "POST") return Json("""{"id":"sub","status":"queued"}""");
            if (polls++ > 0) return Json("""{"id":"sub","status":"error","error":"invalid audio"}""");
            var limited = Json("""{"error":{"code":"limite_peticiones","message":"Wait"}}""", HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return limited;
        }, clock);
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"voizum/subtitles","audio":"AQID","mediaType":"audio/wav"}""", Voiz);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(7) }, clock.Delays);
        Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.DoesNotContain(host.Requests, r => r.Path.Contains("/file"));
    }

    [Fact]
    public async Task Cancel_stops_waiting_before_reposting_short_stt()
    {
        var clock = new Clock(true);
        await using var host = await Start(_ => Json("""{"success":true,"data":{"status":"processing","retry_after_seconds":3}}"""), clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transcriptions") { Content = JsonContent.Create(JsonNode.Parse(Stt)) };
        request.Headers.Add(Supr.Item1, Supr.Item2);
        using var cancel = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancel.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(host.Requests);
    }
}
