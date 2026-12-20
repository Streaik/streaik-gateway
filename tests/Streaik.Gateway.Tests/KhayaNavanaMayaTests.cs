using System.Buffers.Binary;
using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.KhayaAI;
using Streaik.Providers.MayaResearch;
using Streaik.Providers.Navana;

namespace Streaik.Gateway.Tests;

public sealed class KhayaNavanaMayaTests
{
    private static readonly (string, string) Khaya = ("X-KhayaAI-Key", "khaya-fixture");
    private static readonly (string, string) Navana = ("X-Navana-Key", "navana-fixture");
    private static readonly (string, string) Maya = ("X-MayaResearch-Key", "maya-fixture");

    [Fact]
    public async Task Discovery_uses_Khaya_service_specific_codes_and_documented_static_rosters()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/tts/v1/languages" => FixtureHost.Json("""{"languages":{"Asante Twi":"twi","Likoonli":"lxn"}}"""),
            "/tts/v1/speakers" => FixtureHost.Json("""{"speakers":{"Multilingual":["male_low","female"]}}"""),
            "/asr/v1/languages" => FixtureHost.Json("""{"languages":[{"code":"xon_likoonli","name":"Likoonli"}]}"""),
            "/translate/v1/languages" => FixtureHost.Json("""{"languages":{"eng":"English","twi":"Twi"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Khaya, Navana, Maya);
        var models = (await Body(response))["data"]!.AsArray();
        var ids = models.Select(model => (string)model!["id"]!).ToArray();
        Assert.Contains("khayaai/text-to-speech/lxn/female", ids);
        Assert.Contains("khayaai/speech-recognition/xon_likoonli", ids);
        Assert.Contains("khayaai/translation/twi-eng", ids);
        Assert.Contains("navana/or-general-v3-8khz", ids);
        Assert.Contains("navana/tts/zoya", ids);
        Assert.Equal(26, ids.Count(id => id.StartsWith("mayaresearch/maya-calyx/")));
        Assert.Contains("mayaresearch/maya-calyx/Shailika", ids);
        Assert.DoesNotContain(models, model => model!["tags"]?.ToJsonString().Contains("realtime") == true);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + Khaya.Item2, request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Khaya_streams_synthesis_and_preserves_binary_and_raw_transcript()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/tts/v1/synthesize")
            {
                Assert.Equal("atw", (string?)request.Body!["language"]);
                Assert.Equal("female", (string?)request.Body!["speaker_id"]);
                Assert.True((bool?)request.Body!["stream"]);
                Assert.Equal("mp3", (string?)request.Body!["format"]);
                Assert.Equal(7, (int?)request.Body!["future"]!["n"]);
                return Audio("audio/mp3", "X-Estimated-Credit-Cost", "5");
            }
            Assert.StartsWith("/asr/v1/transcribe?", request.Path);
            Assert.Contains("language=xon_likoonli", request.Path);
            Assert.Contains("timestamps=word", request.Path);
            Assert.Equal("video/mp4", request.ContentType);
            Assert.Equal("\u0001\u0002\u0003\u0004", request.RawBody);
            return FixtureHost.Json("""{"text":"Akwaaba","timings":{"words":[{"word":"Akwaaba","start":0.125,"end":0.75}],"segments":[]},"future":[false,null]}""");
        });
        using var speech = await host.PostAsync("/api/speech/stream", """
            {"model":"khayaai/text-to-speech/atw/female","text":[{"text":"hello"}],"outputFormat":{"type":"mp3"},
             "providerOptions":{"khayaai":{"future":{"n":7}}}}
            """, Khaya);
        var events = await GatewayTests.Success(speech);
        Assert.Contains("AQIDBA==", events);
        Assert.Contains("X-Estimated-Credit-Cost", events, StringComparison.OrdinalIgnoreCase);
        using var asr = await host.PostAsync("/api/transcriptions", """
            {"model":"khayaai/speech-recognition/xon_likoonli","audio":"AQIDBA==","mediaType":"video/mp4",
             "providerOptions":{"khayaai":{"timestamps":"word","language":"twi"}}}
            """, Khaya);
        var transcript = await Body(asr);
        Assert.Equal("Akwaaba", (string?)transcript["text"]);
        Assert.Equal(.75, (double?)transcript["segments"]![0]!["endSecond"]);
        Assert.Equal("[false,null]", transcript["providerMetadata"]!["khayaai"]!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task Khaya_translation_on_compatibility_chat_uses_last_turn_and_preserves_warnings()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/translate/v1/translate", request.Path);
            Assert.Equal("Good morning", (string?)request.Body!["text"]);
            Assert.Equal("eng", (string?)request.Body!["source_language"]);
            Assert.Equal("twi", (string?)request.Body!["target_language"]);
            return FixtureHost.Json("""{"text":"Maakye","source_language":"eng","target_language":"twi","warnings":["partial fallback"],"future":9007199254740993}""");
        });
        using var result = await host.PostAsync("/api/chat", """
            {"model":"khayaai/translation/eng-twi","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"Prior turn"}]},
             {"id":"a","role":"assistant","parts":[{"type":"text","text":"Earlier"}]},
             {"id":"u2","role":"user","parts":[{"type":"text","text":"Good morning"}]}]}
            """, Khaya);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("Maakye", wire);
        Assert.Contains("partial fallback", wire);
        Assert.Contains("9007199254740993", wire);
    }

    [Fact]
    public async Task Navana_uploads_the_native_multipart_once_and_keeps_diagnostics()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("stt.navana.ai", request.Host);
            Assert.Equal("/api/transcribe", request.Path);
            Assert.Equal(Navana.Item2, request.Headers["X-Api-Key"]);
            var form = request.RawBody!;
            Assert.Contains("hi-banking-v2-8khz", form);
            Assert.Contains("name=audio_file", form);
            Assert.Contains("b8fe9e61-8e16-40f6-8ece-e96556ea8463", form);
            Assert.Contains("[{\"phrase\":\"Bodhi\",\"score\":2.5}]", form);
            return FixtureHost.Json("""{"text":"Bodhi","call_id":"fixture-call","status":"success","aux_info":{"confidence":0.94,"segments_meta":[{"token_ids":[8,1]}]}}""");
        });
        using var result = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"navana/hi-banking-v2-8khz","audio":"AQIDBA==","inputAudioFormat":{"type":"wav"},"includeRawChunks":true,
             "providerOptions":{"navana":{"aux":true,"parse_number":false,"transaction_id":"b8fe9e61-8e16-40f6-8ece-e96556ea8463",
              "hotwords":[{"phrase":"Bodhi","score":2.5}]}}}
            """, Navana);
        var events = await GatewayTests.Success(result);
        Assert.Contains("fixture-call", events);
        Assert.Contains("token_ids", events);
        Assert.Contains("\"type\":\"finish\"", events);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Navana_uses_actual_float_audio_headers_and_returns_playable_inline_audio()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("tts.navana.ai", request.Host);
            Assert.Equal("/tts/bytes", request.Path);
            Assert.Equal(Navana.Item2, request.Headers["X-API-Key"]);
            Assert.Equal("zoya", (string?)request.Body!["voice"]);
            Assert.Equal("bn", (string?)request.Body!["lang"]);
            Assert.True((bool?)request.Body!["romanized"]);
            var response = Audio("application/octet-stream", "X-Sample-Rate", "16000");
            response.Headers.Add("X-Encoding", "float32");
            response.Headers.Add("X-Audio-Duration-Ms", "1");
            return response;
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"navana/tts/zoya","text":"hello","language":"bn","providerOptions":{"navana":{"romanized":true}}}
            """, Navana);
        var result = await Body(speech);
        var wave = Convert.FromBase64String((string)result["audio"]!["base64"]!);
        Assert.True(wave.AsSpan().StartsWith("RIFF"u8));
        Assert.Equal(3, BinaryPrimitives.ReadInt16LittleEndian(wave.AsSpan(20)));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(24)));
        Assert.Equal(16000, (int?)result["providerMetadata"]!["navana"]!["sampleRate"]);

        using var chat = await host.PostAsync("/api/chat", """
            {"model":"navana/tts/zoya","providerMetadata":{"navana":{"lang":"bn","romanized":true}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, Navana);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("audio/wav", wire);
        Assert.Contains("16000", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Maya_preserves_case_and_streams_actual_rate_without_realtime_credentials()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/tts", request.Path);
            Assert.Equal("Bearer " + Maya.Item2, request.Headers["Authorization"]);
            Assert.False(string.IsNullOrWhiteSpace(request.Headers["User-Agent"]));
            Assert.Equal("Maya Calyx", (string?)request.Body!["model"]);
            Assert.Equal("SagarM", (string?)request.Body!["voice"]);
            Assert.Equal(8000, (int?)request.Body!["sample_rate"]);
            Assert.Equal("mulaw", (string?)request.Body!["encoding"]);
            return Audio("audio/basic; rate=16000", "X-Request-Id", "maya-id");
        });
        using var speech = await host.PostAsync("/api/speech/stream", """
            {"model":"mayaresearch/maya-calyx/SagarM","text":[{"text":"Hi"}],"outputFormat":{"type":"mulaw","rate":8000}}
            """, Maya);
        var events = await GatewayTests.Success(speech);
        Assert.Contains("\"type\":\"mulaw\",\"rate\":16000", events);
        Assert.Contains("maya-id", events);
        foreach (var (provider, model, key) in new[] { ("mayaresearch", "maya-calyx", Maya), ("navana", "tts", Navana), ("khayaai", "speech-recognition", Khaya) })
        {
            using var realtime = await host.PostAsync($"/api/realtime/token/{provider}/{model}", "{}", key);
            Assert.False(realtime.IsSuccessStatusCode);
        }
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Maya_HTTP_stream_yields_audio_before_the_provider_finishes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var source = new System.IO.Pipelines.Pipe();
        await source.Writer.WriteAsync(new byte[] { 1, 2 }, deadline.Token);
        await using var host = await Start(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(source.Reader.AsStream()) { Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("audio/L16; rate=16000; channels=1") } }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/speech/stream")
        {
            Content = new StringContent("""{"model":"mayaresearch/maya-calyx/Aarav","text":[{"text":"Hello"}]}""", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Maya.Item1, Maya.Item2);
        try
        {
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            while (await reader.ReadLineAsync(deadline.Token) is { } line && !line.Contains("AQI=", StringComparison.Ordinal)) { }
            await source.Writer.WriteAsync(new byte[] { 3, 4 }, deadline.Token);
            await source.Writer.CompleteAsync();
            Assert.Contains("AwQ=", await reader.ReadToEndAsync(deadline.Token));
        }
        finally { await source.Writer.CompleteAsync(); }
    }

    [Fact]
    public async Task Upstream_errors_are_not_returned_as_audio()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":"origin_unreachable","request_id":"failed-call"}""", HttpStatusCode.BadGateway));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"mayaresearch/maya-calyx/Aarav","input":"Hello"}""", Maya);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("audio/", response.Content.Headers.ContentType?.MediaType ?? "");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddKhayaAI().AddNavana().AddMayaResearch(),
            additionalHttpClients: ["khayaai", "navana", "navana-stt", "mayaresearch"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Audio(string type, string header, string value)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
        response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type);
        response.Headers.Add(header, value);
        return response;
    }
}
