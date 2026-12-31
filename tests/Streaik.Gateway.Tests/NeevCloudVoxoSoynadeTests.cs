using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class NeevCloudVoxoSoynadeTests
{
    private static readonly (string, string) Neev = ("X-Neevcloud-Key", "neev-test"), Vox = ("X-Voxo-Key", "voxo-test"), Soy = ("X-Soynade-Key", "soy-test");
    private const string Chat = "/v1/chat/completions", Speech = "/v1/audio/speech", Transcript = "/v1/audio/transcriptions";
    private const string All = """{"id":"both","attributes":{"context_window":128000,"supported_apis":["/v1/chat/completions","/anthropic/v1/messages","/v1/responses","/v1/audio/speech"]}}""";
    private sealed class Clock(bool hold = false) : TimeProvider
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waiting.TrySetResult();
            return base.CreateTimer(callback, state, hold ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
        }
    }
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, Clock? clock = null) => StartAsync(handler,
        services => services.AddNeevCloud().AddVOXO().AddSoynade().AddSingleton<TimeProvider>(clock ?? new Clock()),
        additionalHttpClients: ["neevcloud", "voxo", "voxo-assets", "soynade"]);
    private static HttpResponseMessage Audio(string type = "audio/wav") => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };

    [Fact]
    public async Task Discovery_requires_credentials_and_keeps_model_types_distinct()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Json("{\"data\":[" + All + ", {\"id\":\"unknown\",\"attributes\":{\"supported_apis\":[\"/other\"]}}]}"),
            "/openai/v1/models" => Json("""{"data":[{"id":"oolel-speech-v1"},{"id":"next"},{"id":"next"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Neev, Soy, Vox);
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        string[] Types(string id) => catalog.Where(m => (string?)m!["id"] == id).Select(m => (string)m!["type"]!).Order().ToArray();
        Assert.Equal(new[] { "language", "speech" }, Types("neevcloud/both"));
        Assert.Empty(Types("neevcloud/unknown"));
        Assert.Contains(catalog, m => (int?)m?["context_window"] == 128000);
        Assert.Equal(new[] { "language", "transcription" }, Types("soynade/oolel-speech-v1"));
        Assert.Null(catalog.Single(m => (string?)m!["id"] == "soynade/oolel-speech-v1" && (string?)m["type"] == "transcription")!["pricing"]);
        Assert.Equal(new[] { "language" }, Types("soynade/next"));
        Assert.Equal(new[] { "speech" }, Types("soynade/oolel-voices-v3"));
        Assert.Empty(Types("soynade/oolel-voices-v2"));
        Assert.Empty(Types("soynade/oolel-voices-v1"));
        Assert.Equal(new[] { "speech" }, Types("voxo/higgs-tts-3-4b"));
        Assert.Equal(new[] { "transcription" }, Types("voxo/whisper-large-v3"));
    }

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData("/v1/responses", "/v1/responses", true)]
    [InlineData("/v1/messages", "/anthropic/v1/messages", false)]
    [InlineData("/api/chat", Chat, true)]
    public async Task Neev_native_protocols_use_bearer_and_model_capabilities_without_prior_listing(string route, string path, bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("inference.ai.neevcloud.com", r.Host);
            Assert.Equal("Bearer neev-test", r.Headers["Authorization"]);
            Assert.Equal("org", r.Headers["OrgID"]);
            Assert.Equal("project", r.Headers["ProjectID"]);
            if (r.Path == "/v1/models/both") return Json(All);
            Assert.Equal(path, r.Path);
            Assert.Equal("both", (string?)r.Body!["model"]);
            if (route == "/v1/messages")
            {
                Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
                Assert.False(r.Headers.ContainsKey("x-api-key"));
            }
            return Reply(r with { Path = path.Replace("/anthropic/", "/") });
        });
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "neevcloud/both", stream).ToJsonString(), Neev,
            ("OrgID", "org"), ("ProjectID", "project"));
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Neev_translates_only_to_an_advertised_endpoint_and_rejects_non_speech()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models/only" => Json("""{"id":"only","attributes":{"supported_apis":["/v1/responses"]}}"""),
            "/v1/responses" => Reply(r),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var chat = await host.PostAsync(Chat, GatewayTests.Request(Chat, "neevcloud/only", false).ToJsonString(), Neev);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        using var speech = await host.PostAsync(Speech, """{"model":"neevcloud/only","input":"Hi"}""", Neev);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, speech.StatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Neev_speech_only_chat_reuses_the_scoped_lookup_and_sends_native_voice()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models/speaker" => Json("""{"id":"speaker","attributes":{"supported_apis":["/v1/audio/speech"]}}"""),
            Speech => Audio("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var result = await host.PostAsync("/api/chat", """
            {"model":"neevcloud/speaker","messages":[{"id":"a","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"neevcloud":{"voice":"alloy","speed":1.25}}}
            """, Neev);
        Assert.Contains("synthesize_speech", await GatewayTests.Success(result));
        Assert.Single(host.Requests, r => r.Method == "GET");
        Assert.Equal(1.25, (double?)host.Requests.Last().Body!["speed"]);
    }

    [Fact]
    public async Task Neev_speech_and_VOXO_compatible_speech_keep_their_own_wire_formats()
    {
        await using var host = await Start(r => r.Path == "/v1/models/both" ? Json(All) : Audio("audio/mpeg"));
        using var first = await host.PostAsync(Speech, """{"model":"neevcloud/both","input":"Hi","voice":"alloy","speed":1.25}""", Neev);
        await GatewayTests.Success(first);
        Assert.Equal("mp3", (string?)host.Requests.Last().Body!["response_format"]);
        using var second = await host.PostAsync("/api/speech/stream", """{"model":"voxo/higgs-tts-3-4b","text":[{"type":"text","text":"Hello"}],"outputFormat":{"type":"mp3"}}""", Vox);
        Assert.Contains("AQID", await GatewayTests.Success(second));
        var request = host.Requests.Last();
        Assert.Equal(Speech, request.Path);
        Assert.Equal("Bearer voxo-test", request.Headers["Authorization"]);
        Assert.Null(request.Body!["voice"]);
        Assert.Null(request.Body["task_type"]);
    }

    [Fact]
    public async Task VOXO_cancellation_while_waiting_does_not_poll_or_resubmit()
    {
        var clock = new Clock(hold: true);
        await using var host = await Start(_ => Json("""{"id":"job_1","status":"queued"}"""), clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, Speech)
            { Content = JsonContent.Create(new { model = "voxo/higgs-tts-3-4b", input = "hello", seed = 42 }) };
        request.Headers.Add(Vox.Item1, Vox.Item2);
        using var cancel = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancel.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("voxo/higgs-tts-3-4b", "opus")]
    [InlineData("voxo/higgs-tts-3-4b", "mp3")]
    [InlineData("soynade/oolel-voices-v3", "mp3")]
    public async Task HTTP_audio_arrives_before_upstream_eof(string model, string format)
    {
        var pipe = new Pipe();
        var soy = model.StartsWith("soynade/", StringComparison.Ordinal);
        await using var host = await Start(r =>
        {
            Assert.Equal(soy ? "/v1/text-to-speech" : Speech, r.Path);
            if (soy) Assert.True((bool)r.Body!["stream"]!);
            return new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream())
                { Headers = { ContentType = new(format == "opus" ? "audio/opus" : "audio/mpeg") } } };
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, Speech)
            { Content = JsonContent.Create(new { model, input = "Hello", response_format = format, stream_format = "audio" }) };
        var key = soy ? Soy : Vox;
        request.Headers.Add(key.Item1, key.Item2);
        try
        {
            await pipe.Writer.WriteAsync(new byte[] { 1, 2, 3 }, deadline.Token);
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            var bytes = new byte[3];
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            await stream.ReadExactlyAsync(bytes, deadline.Token);
            Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        }
        finally { await pipe.Writer.CompleteAsync(); }
    }

    [Fact]
    public async Task VOXO_streaming_speech_parts_map_to_one_ordered_dialogue()
    {
        await using var host = await Start(r => r.Path == "/v1/generations"
            ? Json("""{"id":"job_2","status":"succeeded","outputs":[{"download_url":"https://assets.example.org/audio"}]}""") : Audio());
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"voxo/higgs-tts-3-4b","text":[{"type":"text","voice":"a","text":"Hello"},
            {"type":"text","voice":"b","text":"Hi","providerOptions":{"voxo":{"controls":{"style":"whispering"}}}}]}
            """, Vox);
        Assert.Contains("AQID", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST").Body!;
        Assert.Equal("tts_dialogue", (string?)sent["task_type"]);
        Assert.Equal("a", (string?)sent["turns"]![0]!["voice_id"]);
        Assert.Equal("whispering", (string?)sent["turns"]![1]!["controls"]!["style"]);
    }

    [Fact]
    public async Task Dialogue_polls_in_order_and_downloads_without_credentials()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/generations" => Json("""{"id":"job_1","status":"queued"}"""),
            "/v1/generations/job_1" => Json("""{"id":"job_1","status":"succeeded","outputs":[{"download_url":"https://assets.example.org/audio?private=1"}],"usage":{"credits":2}}"""),
            "/audio?private=1" => Audio(),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"voxo/higgs-tts-3-4b","text":"","providerOptions":{"voxo":{"turns":[
              {"text":"Hello <|sfx:sigh|>","voice_id":"a","controls":{"style":"whispering"}},{"text":"Hi","voice_id":"b"}]}}}
            """, Vox);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("credits", wire);
        Assert.DoesNotContain("private=1", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        var body = host.Requests.First().Body!;
        Assert.Equal("tts_dialogue", (string?)body["task_type"]);
        Assert.Equal("Hello <|sfx:sigh|>", (string?)body["turns"]![0]!["text"]);
        Assert.Equal("b", (string?)body["turns"]![1]!["voice_id"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Expressive_failure_never_retries_creation_or_downloads(string status)
    {
        await using var host = await Start(_ => Json($$"""{"id":"job_1","status":"{{status}}"}"""));
        using var response = await host.PostAsync(Speech, """{"model":"voxo/higgs-tts-3-4b","input":"Hi","controls":{"emotion":"awe"},"seed":0}""", Vox);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("tts", (string?)Assert.Single(host.Requests).Body!["task_type"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Multipart_transcription_and_translation_do_not_leak_routing_fields(bool translate)
    {
        await using var host = await Start(_ => Json("""{"text":"Bonjour","usage":{"native":4}}"""));
        using var form = new MultipartFormDataContent { { new StringContent(translate ? "soynade/oolel-speech-v1" : "voxo/whisper-large-v3"), "model" },
            { new ByteArrayContent([1, 2, 3]), "file", "clip.wav" }, { new StringContent("json"), "response_format" } };
        if (translate) { form.Add(new StringContent("wo"), "language"); form.Add(new StringContent("fr"), "target_language"); }
        using var response = await host.PostFormAsync(Transcript, form, translate ? Soy : Vox);
        Assert.Contains("native", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(translate ? "/v1/audio/translations" : Transcript, sent.Path);
        if (translate) { Assert.Contains("source_language", sent.RawBody); Assert.DoesNotContain("model", sent.RawBody); }
        else Assert.Contains("whisper-large-v3", sent.RawBody);
    }

    [Fact]
    public async Task Soynade_hosted_transcription_and_explicit_text_translation_have_no_model_field()
    {
        await using var host = await Start(r => r.Path switch
        {
            Transcript => Json("""{"text":"Nanga def?"}"""),
            "/v1/translations" => Json("""{"translated_text":"Bonjour","source_language":"wo","target_language":"fr"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var asr = await host.PostAsync("/api/transcriptions", """{"model":"soynade/oolel-speech-v1","audio":"https://example.org/a.wav"}""", Soy);
        Assert.Contains("Nanga", await GatewayTests.Success(asr));
        using var translated = await host.PostAsync(Chat, """{"model":"soynade/oolel-speech-v1","messages":[{"role":"user","content":"Nanga def?"}],"soynade":{"target_language":"fr","system_prompt":"formal"}}""", Soy);
        Assert.Contains("Bonjour", await GatewayTests.Success(translated));
        Assert.All(host.Requests, r => Assert.Null(r.Body!["model"]));
        Assert.Equal("formal", (string?)host.Requests.Last().Body!["system_prompt"]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Soynade_charges_only_complete_text_usage(bool audio, bool complete)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/openai/v1/chat/completions", r.Path);
            var raw = JsonNode.Parse("""{"id":"c","model":"oolel-speech-v1","choices":[{"index":0,"message":{"role":"assistant","content":"Hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"future":9}}""")!;
            if (!complete) raw["usage"]!.AsObject().Remove("completion_tokens");
            return Json(raw.ToJsonString());
        });
        var content = audio ? """[{"type":"input_audio","input_audio":{"data":"AQID","format":"wav"}},{"type":"text","text":"Translate"}]""" : "\"Translate\"";
        using var response = await host.PostAsync(Chat, $$"""{"model":"soynade/oolel-speech-v1","messages":[{"role":"user","content":{{content}}}]}""", Soy);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(9, (int?)result["usage"]!["future"]);
        Assert.Equal(complete && !audio ? 0.000027m : (decimal?)null, (decimal?)result["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Soynade_web_chat_preserves_mixed_hosted_and_inline_audio_order()
    {
        await using var host = await Start(r => Reply(r with { Path = Chat }));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"soynade/oolel-speech-v1","messages":[{"role":"user","id":"m","parts":[
              {"type":"file","mediaType":"audio/wav","url":"https://example.org/a.wav"},{"type":"text","text":"Compare"},
              {"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Soy);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/openai/v1/chat/completions", sent.Path);
        Assert.Equal(new[] { "audio_url", "text", "input_audio" }, sent.Body!["messages"]![0]!["content"]!.AsArray().Select(p => (string)p!["type"]!));
    }

    [Fact]
    public async Task Soynade_stream_error_has_one_terminal_frame()
    {
        await using var host = await Start(_ => Sse("""{"id":"c","model":"oolel-speech-v1","choices":[{"index":0,"delta":{"content":"partial"}}]}""",
            """{"error":{"message":"interrupted"}}""", "[DONE]"));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "soynade/oolel-speech-v1", true).ToJsonString(), Soy);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("partial", wire);
        Assert.Equal(2, wire.Split("interrupted").Length);
        Assert.Equal(2, wire.Split("[DONE]").Length);
    }

    [Fact]
    public async Task Soynade_stream_preserves_seed_and_prices_delivered_text_once()
    {
        const string seed = "9223372036854775807";
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/text-to-speech", r.Path);
            Assert.True((bool)r.Body!["stream"]!);
            Assert.Equal(seed, (string?)r.Body["seed"]);
            Assert.Equal("nadia", (string?)r.Body["reference_voice"]);
            var audio = Audio();
            audio.Headers.Add("X-Generation-Seed", seed);
            return audio;
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"soynade/oolel-voices-v2","text":[{"type":"text","text":"Hi"}],"language":"fr","voice":"nadia",
             "providerOptions":{"soynade":{"seed":"9223372036854775807","cfg_weight":0,"max_tokens":1500}}}
            """, Soy);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(seed, wire);
        Assert.Contains("AQID", wire);
        Assert.Equal(2, wire.Split("0.00044").Length);
    }

    [Theory]
    [InlineData("{\"language\":\"bm\",\"reference_voice\":\"clara\"}")]
    [InlineData("{\"reference_audio_url\":\"https://example.org/a.wav\"}")]
    [InlineData("{\"max_tokens\":1501}")]
    [InlineData("{\"seed\":\"9223372036854775808\"}")]
    public async Task Soynade_rejects_invalid_synthesis_before_inference(string options)
    {
        await using var host = await Start(_ => Audio());
        using var response = await host.PostAsync(Speech, $$"""{"model":"soynade/oolel-voices-v3","input":"Hi","soynade":{{options}}}""", Soy);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }
}
