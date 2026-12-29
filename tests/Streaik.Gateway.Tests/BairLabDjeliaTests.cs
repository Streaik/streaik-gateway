using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using Xunit;

namespace Streaik.Gateway.Tests;

public class BairLabDjeliaTests
{
    private static readonly (string, string) Djelia = ("X-Djelia-Key", "djelia-fixture");
    private static readonly (string, string) BairLab = ("X-BairLab-Key", "bairlab-fixture");
    private const string DjeliaPath = "/openai/v1/";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Transcriptions = "/v1/audio/transcriptions", Speech = "/v1/audio/speech";

    [Fact]
    public async Task Discovery_uses_the_authenticated_Djelia_account_list_only()
    {
        await using var host = await Start(request => request.Path == DjeliaPath + "models" ? FixtureHost.Json("""
            {"object":"list","data":[{"id":"sunjata-1","created":1735689600,"owned_by":"djelia"},{"id":"jifili-1"},
             {"id":"banjugu-1"},{"id":"djelia-translate-v1"},{"id":"unclassified"}]}
            """) : throw new InvalidOperationException(request.Path));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("djelia/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Djelia, BairLab);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Equal(3, models.Count);
        var types = models.ToDictionary(model => (string)model!["id"]!, model => (string)model!["type"]!);
        Assert.Equal("speech", types["djelia/jifili-1"]);
        Assert.Equal("transcription", types["djelia/sunjata-1"]);
        Assert.Equal("language", types["djelia/banjugu-1"]);
        Assert.Equal("translate", (string?)models.Single(model => (string?)model!["id"] == "djelia/banjugu-1")!["tags"]![0]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.djelia.cloud", sent.Host);
        Assert.Equal("Bearer " + Djelia.Item2, sent.Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    [InlineData(Vercel, true)]
    public async Task Translation_preserves_native_language_pair_and_character_usage(string route, bool stream)
    {
        var usage = new UsageCapture();
        await using var host = await Start(request => request.Stream ? FixtureHost.Sse(
            """{"id":"translation","object":"chat.completion.chunk","created":1735689600,"model":"banjugu-1","choices":[{"index":0,"delta":{"role":"assistant","content":"Aw ni ce"},"finish_reason":null}]}""",
            """{"id":"translation","object":"chat.completion.chunk","created":1735689600,"model":"banjugu-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"translation","object":"chat.completion.chunk","created":1735689600,"model":"banjugu-1","choices":[],"usage":{"prompt_tokens":7,"completion_tokens":8,"total_tokens":15}}""", "[DONE]")
            : FixtureHost.Json("""
                {"id":"translation","object":"chat.completion","created":1735689600,"model":"banjugu-1",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"Aw ni ce"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":7,"completion_tokens":8,"total_tokens":15}}
                """), usage);
        var request = GatewayTests.Request(route, "djelia/banjugu-1", stream);
        var options = JsonNode.Parse("""{"source_language":"fra_Latn","target_language":"bam_Latn"}""");
        if (route == Vercel)
        {
            request["providerMetadata"] = new JsonObject { ["djelia"] = options };
            request["messages"]!.AsArray().Insert(0, JsonNode.Parse("""
                {"id":"earlier","role":"user","parts":[{"type":"text","text":"Do not translate this earlier turn"}]}
                """));
        }
        else request["djelia"] = options;
        if (route == Chat && stream) request["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var response = await host.PostAsync(route, request.ToJsonString(), Djelia);
        var body = await GatewayTests.Success(response);
        Assert.Contains("Aw ni ce", body);
        Assert.Contains("\"unit_type\":\"characters\"", body);
        Assert.Contains("\"input_characters\":7", body);
        Assert.Contains("\"output_characters\":8", body);
        Assert.Contains("\"raw_usage\":{\"prompt_tokens\":7", body);
        Assert.DoesNotContain("\"usage\":{\"prompt_tokens\":7", body);
        Assert.DoesNotContain("\"input_tokens\":7", body);
        if (route == Vercel)
            Assert.Equal(15, (int?)GatewayTests.Part(body, "finish")["messageMetadata"]?["providerMetadata"]?["djelia"]?["usage"]?["total_characters"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(DjeliaPath + "chat/completions", sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("banjugu-1", (string?)sent.Body!["model"]);
        Assert.Equal("fra_Latn", (string?)sent.Body!["djelia"]!["source_language"]);
        Assert.Equal("bam_Latn", (string?)sent.Body!["djelia"]!["target_language"]);
        Assert.Null(sent.Body!["source_language"]);
        Assert.DoesNotContain("earlier turn", sent.Body.ToJsonString());
        var recorded = await usage.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, recorded.Endpoint);
        Assert.Equal(15, recorded.Usage.GetProperty("total_characters").GetInt32());
        Assert.Null(recorded.InputTokens);
        Assert.Null(recorded.OutputTokens);
        Assert.Null(recorded.Cost);
        Assert.Single(usage.Records);
    }

    [Fact]
    public async Task Djelia_keeps_native_upstream_errors()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"error":{"message":"Use sunjata-1 instead.","type":"invalid_request_error","param":"model","code":"model_retired"}}
            """, HttpStatusCode.Gone));
        using var form = AudioForm("djelia/djelia-asr-v2");
        using var response = await host.PostFormAsync(Transcriptions, form, Djelia);
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Contains("model_retired", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Djelia_does_not_convert_token_usage_for_an_explicitly_requested_token_metered_model()
    {
        // The OpenAPI describes this usage contract; the current model guide does not list this model.
        await using var host = await Start(_ => FixtureHost.Json("""
            {"id":"translation","object":"chat.completion","created":1735689600,"model":"djelia-translate-v2",
             "choices":[{"index":0,"message":{"role":"assistant","content":"Aw ni ce"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}
            """));
        using var response = await host.PostAsync(Chat, """
            {"model":"djelia/djelia-translate-v2","messages":[{"role":"user","content":"Bonjour"}],
             "djelia":{"source_language":"fra_Latn","target_language":"bam_Latn"}}
            """, Djelia);
        var result = await Body(response);
        Assert.Equal(5, (int?)result["usage"]!["total_tokens"]);
        Assert.Null(result["metadata"]?["djelia"]);
    }

    [Fact]
    public async Task Djelia_transcribes_verbose_JSON_and_subtitles_and_selects_batch_audio_translation()
    {
        const string subtitle = "WEBVTT\n\n00:00:00.200 --> 00:00:01.100\nAw ni ce\n";
        await using var host = await Start(request => request.Path switch
        {
            DjeliaPath + "audio/translations" => Text("Bonjour", "text/plain"),
            DjeliaPath + "audio/transcriptions" when request.RawBody!.Contains("\r\n\r\nvtt\r\n", StringComparison.Ordinal) => Text(subtitle, "text/vtt"),
            DjeliaPath + "audio/transcriptions" => FixtureHost.Json("""
                {"task":"transcribe","language":"bam","duration":1.25,"text":"Aw ni ce","segments":[{"id":0,"start":0.2,"end":1.1,"text":"Aw ni ce"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var verbose = AudioForm("djelia/whisper-1", ("response_format", "verbose_json"), ("temperature", "0.4"));
        using var transcribed = await host.PostFormAsync(Transcriptions, verbose, Djelia);
        Assert.Equal(1.1, (double?)((await Body(transcribed))["segments"]![0]!["end"]));
        using var vtt = AudioForm("djelia/sunjata-1", ("response_format", "vtt"));
        using var captions = await host.PostFormAsync(Transcriptions, vtt, Djelia);
        Assert.Equal("text/vtt", captions.Content.Headers.ContentType?.MediaType);
        Assert.Equal(subtitle, await GatewayTests.Success(captions));
        using var french = AudioForm("djelia/sunjata-1/translate", ("language", "fra_Latn"), ("temperature", "0.3"), ("response_format", "text"));
        using var translated = await host.PostFormAsync(Transcriptions, french, Djelia);
        Assert.Equal("Bonjour", await GatewayTests.Success(translated));
        using var english = AudioForm("djelia/sunjata-1/translate");
        using var defaultTarget = await host.PostFormAsync(Transcriptions, english, Djelia);
        await GatewayTests.Success(defaultTarget);
        using var translationStream = AudioForm("djelia/sunjata-1/translate", ("stream", "true"));
        using var rejected = await host.PostFormAsync(Transcriptions, translationStream, Djelia);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var subtitleStream = AudioForm("djelia/sunjata-1", ("response_format", "srt"), ("stream", "true"));
        using var rejectedSubtitles = await host.PostFormAsync(Transcriptions, subtitleStream, Djelia);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectedSubtitles.StatusCode);
        var sent = host.Requests.ToArray();
        Assert.Equal(4, sent.Length);
        Assert.Contains("whisper-1", sent[0].RawBody!);
        Assert.Contains("0.4", sent[0].RawBody!);
        Assert.Contains("fra_Latn", sent[2].RawBody!);
        Assert.Contains("sunjata-1", sent[2].RawBody!);
        Assert.DoesNotContain("/translate", sent[2].RawBody!);
        Assert.DoesNotContain("language", sent[3].RawBody!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Djelia_SDK_transcription_requires_the_documented_terminal_sequence(bool complete)
    {
        string[] frames = ["""{"type":"transcript.text.segment","id":"0","start":0.15,"end":1.25,"text":"Aw ni ce"}""",
            """{"type":"transcript.text.delta","delta":"Aw ni ce"}""", """{"type":"transcript.text.done","text":"Aw ni ce"}"""];
        await using var host = await Start(_ => FixtureHost.Sse(complete ? [.. frames, "[DONE]"] : frames));
        using var response = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"djelia/sunjata-1","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true,
             "providerOptions":{"djelia":{"response_format":"text","temperature":0.45}}}
            """, Djelia);
        var body = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.segment", body);
        Assert.Contains("Aw ni ce", body);
        var finish = GatewayTests.StreamParts(body).SingleOrDefault(part => (string?)part["type"] == "finish");
        if (complete) Assert.Equal(1.25, (double?)finish!["segments"]![0]!["endSecond"]);
        else Assert.Null(finish);
        var sent = Assert.Single(host.Requests);
        Assert.Contains("0.45", sent.RawBody!);
        Assert.Contains("\r\n\r\ntrue\r\n", sent.RawBody!);
    }

    [Fact]
    public async Task Djelia_native_transcription_and_speech_SSE_are_forwarded_without_reframing()
    {
        const string asr = "event: transcript.text.segment\ndata: {\"type\":\"transcript.text.segment\",\"text\":\"Aw\",\"start\":0,\"end\":1}\n\n" +
            "data: {\"type\":\"transcript.text.done\",\"text\":\"Aw\"}\n\ndata: [DONE]\n\n";
        const string tts = "data: {\"type\":\"speech.audio.delta\",\"audio\":\"AQID\"}\n\n";
        await using var host = await Start(request => Text(request.Path.EndsWith("transcriptions", StringComparison.Ordinal) ? asr : tts, "text/event-stream"));
        using var form = AudioForm("djelia/sunjata-1", ("stream", "true"));
        using var transcript = await host.PostFormAsync(Transcriptions, form, Djelia);
        Assert.Equal(asr, await GatewayTests.Success(transcript));
        using var speech = await host.PostAsync(Speech, """
            {"model":"djelia/jifili-1","input":"Aw ni ce","stream_format":"sse","voice":"moussa",
             "djelia":{"temperature":0.37,"top_p":0.8,"repetition_penalty":1.2}}
            """, Djelia);
        Assert.Equal(tts, await GatewayTests.Success(speech));
        Assert.Equal(0.37, (double?)host.Requests.Last().Body!["djelia"]!["temperature"]);
        Assert.Equal("sse", (string?)host.Requests.Last().Body!["stream_format"]);
    }

    [Fact]
    public async Task Djelia_raw_speech_preserves_media_type_and_streams_binary_to_the_SDK()
    {
        await using var host = await Start(_ => Binary("audio/L16;rate=16000"));
        using var speech = await host.PostAsync(Speech, """
            {"model":"djelia/tts-1","input":"Aw ni ce","response_format":"l16_16000","stream_format":"audio","voice":"alloy"}
            """, Djelia);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("16000", speech.Content.Headers.ContentType?.Parameters.Single(p => p.Name == "rate").Value);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        using var sdk = await host.PostAsync("/api/speech/stream", """
            {"model":"djelia/jifili-1","text":[{"text":"Aw ni ce"}],"outputFormat":{"type":"l16_16000"},
             "providerOptions":{"djelia":{"temperature":0.6}}}
            """, Djelia);
        Assert.Contains("AQID", await GatewayTests.Success(sdk));
        var sent = host.Requests.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal("tts-1", (string?)sent[0].Body!["model"]);
        Assert.Equal("alloy", (string?)sent[0].Body!["voice"]);
        Assert.Equal("l16_16000", (string?)sent[1].Body!["response_format"]);
        Assert.Equal("audio", (string?)sent[1].Body!["stream_format"]);
        Assert.Equal(0.6, (double?)sent[1].Body!["djelia"]!["temperature"]);
        Assert.Null(sent[1].Body!["temperature"]);
    }

    [Fact]
    public async Task BairLab_maps_only_documented_audio_requests_and_keeps_native_result_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/stt" => FixtureHost.Json("""
                {"id":"stt_123","text":"Abeg, wait small.","language":"pcm","confidence":0.98,"segments":[{"start":0,"end":2.5,"text":"Abeg, wait small."}]}
                """),
            "/v1/tts" => Binary("audio/mpeg"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"bairlab/stt","audio":"data:audio/wav;base64,AQID","providerOptions":{"bairlab":{"language":"pcm","diarization":true}}}
            """, BairLab);
        var parsed = await Body(sdk);
        Assert.Equal("Abeg, wait small.", (string?)parsed["text"]);
        Assert.Equal("pcm", (string?)parsed["language"]);
        Assert.Equal(2.5, (double?)parsed["segments"]![0]!["endSecond"]);
        Assert.Equal(0.98, (double?)parsed["providerMetadata"]!["bairlab"]!["confidence"]);
        Assert.Null(parsed["durationInSeconds"]);
        using var speech = await host.PostAsync(Speech, """
            {"model":"bairlab/tts","input":"Abeg","voice_id":"kofi_cm"}
            """, BairLab);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        using var streamForm = AudioForm("bairlab/stt", ("stream", "true"));
        using var rejected = await host.PostFormAsync(Transcriptions, streamForm, BairLab);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var rejectedSpeech = await host.PostAsync("/api/speech/stream", """
            {"model":"bairlab/tts","text":[{"text":"Abeg"}],"providerOptions":{"bairlab":{"voice_id":"kofi_cm"}}}
            """, BairLab);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectedSpeech.StatusCode);
        var sent = host.Requests.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.All(sent, request => Assert.Equal("Bearer " + BairLab.Item2, request.Headers["Authorization"]));
        Assert.Equal("api.bairlab.com", sent[0].Host);
        Assert.Matches("name=\"?audio\"?;", sent[0].RawBody!);
        Assert.DoesNotContain("model", sent[0].RawBody!);
        Assert.Contains("\r\n\r\npcm\r\n", sent[0].RawBody!);
        Assert.Contains("\r\n\r\ntrue\r\n", sent[0].RawBody!);
        Assert.Equal("Abeg", (string?)sent[1].Body!["text"]);
        Assert.Equal("kofi_cm", (string?)sent[1].Body!["voice_id"]);
        Assert.Equal(2, sent[1].Body!.AsObject().Count);
    }

    [Theory]
    [InlineData("bairlab", "stt", "tts", "/v1/stt", "/v1/tts")]
    [InlineData("djelia", "sunjata-1", "jifili-1", DjeliaPath + "audio/transcriptions", DjeliaPath + "audio/speech")]
    public async Task Vercel_chat_returns_provider_executed_media_results(string provider, string asr, string tts, string asrPath, string ttsPath)
    {
        var key = provider == "djelia" ? Djelia : BairLab;
        await using var host = await Start(request => request.Path == asrPath ? FixtureHost.Json("""{"text":"Test transcript"}""")
            : request.Path == ttsPath ? Binary("audio/mpeg") : throw new InvalidOperationException(request.Path));
        using var transcript = await host.PostAsync(Vercel, $$"""
            {"model":"{{provider}}/{{asr}}","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, key);
        var text = await GatewayTests.Success(transcript);
        Assert.Contains("tool-output-available", text);
        Assert.Contains("Test transcript", text);
        var option = provider == "djelia" ? "\"temperature\":0.55" : "\"voice_id\":\"kofi_cm\"";
        using var synthesis = await host.PostAsync(Vercel, $$"""
            {"model":"{{provider}}/{{tts}}","providerMetadata":{"{{provider}}":{ {{option}} } },
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, key);
        var speech = await GatewayTests.Success(synthesis);
        Assert.Contains("tool-output-available", speech);
        Assert.Contains("audio/mpeg", speech);
        Assert.Contains("AQID", speech);
        Assert.Equal(2, host.Requests.Count);
        var spoken = host.Requests.Last().Body!;
        if (provider == "djelia") Assert.Equal(0.55, (double?)spoken["djelia"]!["temperature"]);
        else Assert.Equal("kofi_cm", (string?)spoken["voice_id"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, UsageCapture? usage = null)
        => FixtureHost.StartAsync(handler, configure: services =>
        {
            services.AddBairLab().AddDjelia();
            if (usage is null) return;
            services.AddSingleton<IUsageWriter>(usage);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, configureApp: app =>
        {
            if (usage is null) return;
            app.Use((context, next) =>
            {
                context.User = new(new ClaimsIdentity([new("tid", "11111111-1111-4111-8111-111111111111"), new("oid", "55555555-5555-4555-8555-555555555555")], "test"));
                return next(context);
            });
        }, additionalHttpClients: ["bairlab", "djelia"]);

    private sealed class UsageCapture : IUsageWriter
    {
        public ConcurrentQueue<UsageRecord> Records { get; } = new();
        public TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            First.TrySetResult(record);
            return Task.CompletedTask;
        }
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static MultipartFormDataContent AudioForm(string model, params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "clip.wav");
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        return form;
    }

    private static HttpResponseMessage Text(string text, string type) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };

    private static HttpResponseMessage Binary(string type)
    {
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return new(HttpStatusCode.OK) { Content = audio };
    }
}
