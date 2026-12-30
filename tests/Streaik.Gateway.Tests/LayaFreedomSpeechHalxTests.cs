using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LayaFreedomSpeechHalxTests
{
    private static readonly (string, string) Laya = ("X-LayaAI-Key", "laya_fixture");
    private static readonly (string, string) Hal = ("X-HALX-Key", "hal_fixture");
    private static readonly (string, string) Freedom = ("X-FreedomSpeech-Key", "freedom_fixture");
    private const string AudioModel = "freedomspeech/freedomspeech";
    private const string Diarized = """
        {"task":"transcribe","text":"Agent: Hello","duration":12.5,"processingTime":3.2,"language":"kk",
         "segments":[{"id":"seg_001","speaker":"Agent","start":1.128,"end":3.512,"text":"Hello"}]}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddLayaAI().AddFreedomSpeech().AddHALX(),
            additionalHttpClients: ["layaai", "halx", "freedomspeech", "freedomspeech-voices"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Models_use_key_gated_static_decisions_and_an_unauthenticated_public_voice_list()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            [{"id":"tomiris","name":"Tomiris","type":"builtin"},{"id":"call_center_alua","name":"Call center Alua","type":"custom"},
             {"id":"tomiris"},{"id":""},{"id":"bad/path"}]
            """));
        using var unkeyed = await host.GetAsync("/v1/models", Laya);
        var first = (await Read(unkeyed))["data"]!.AsArray();
        Assert.DoesNotContain(first, x => x!["id"]!.ToString().StartsWith("halx/", StringComparison.Ordinal));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Laya, Hal, Freedom);
        var rows = (await Read(response))["data"]!.AsArray();
        foreach (var id in new[] { "layaai/english", "layaai/multilingual", "halx/thx-01" })
            Assert.Equal("decision", (string?)Assert.Single(rows, r => (string?)r!["id"] == id)!["type"]);
        var audio = rows.Where(r => r!["id"]!.ToString().StartsWith("freedomspeech/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, audio.Length);
        Assert.Equal(new[] { "speech", "transcription" }, audio.Where(r => (string?)r!["id"] == AudioModel).Select(r => r!["type"]!.ToString()).Order());
        Assert.DoesNotContain(audio, r => r!.ToString().Contains("realtime", StringComparison.Ordinal));
        var custom = Assert.Single(audio, r => (string?)r!["id"] == AudioModel + "/call_center_alua")!;
        Assert.Equal("voice", (string?)custom["tags"]![0]);
        Assert.Equal("Call center Alua", (string?)custom["name"]);
        var discovery = Assert.Single(host.Requests);
        Assert.Equal(("GET", "freedomspeech.kz", "/api/voices"), (discovery.Method, discovery.Host, discovery.Path));
        Assert.False(discovery.Headers.ContainsKey("Authorization"));
        Assert.False(discovery.Headers.ContainsKey("X-API-Key"));
    }

    [Theory]
    [InlineData("/api/decisions", "english", "convaiinnovations/laya", "0", 1)]
    [InlineData("/api/decisions", "multilingual", "convaiinnovations/laya-multilingual", "165", 1)]
    [InlineData("/v1/decisions", "english", "english", "1000", 1)]
    [InlineData("/v1/decisions", "multilingual", "convaiinnovations/laya-multilingual", "1001", 2)]
    [InlineData("/api/decisions", "english", "english", "null", null)]
    public async Task Laya_rounds_only_the_bill(string path, string alias, string served, string tokens, int? units)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"model":"{{{served}}}","answers":{"x":{"type":"noul","noul":0.76,"confidence":0.76}},"request_id":"r1",
             "usage":{"input_tokens":{{{tokens}}},"output_tokens":0},"billing":{"mode":"key"},"routing":{"lane":"test"},"timing":{"infer_ms":25}}
            """));
        var sdk = path == "/api/decisions";
        using var response = await host.PostAsync(path, sdk ? $$$$"""
            {"model":"layaai/{{{{alias}}}}","state":[{"type":"json","value":[{"ticket":7}]}],"questions":{"x":{"type":"boolean","instructions":"Escalate?"}}}
            """ : $$"""
            {"model":"layaai/{{alias}}","input":"ticket","questions":[{"name":"x","type":"predicate","instructions":"Escalate?"}]}
            """, Laya);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("laya-model.com", "/v1/decide"), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Laya.Item2, sent.Headers["Authorization"]);
        Assert.Equal(alias, (string?)sent.Body!["model"]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["x"]!["type"]);
        if (sdk)
        {
            Assert.Equal(7, (int?)sent.Body["state"]![0]!["ticket"]);
            Assert.Equal("r1", (string?)result["response"]!["id"]);
        }
        else Assert.Equal(alias, (string?)result["model"]);
        var metadata = result["providerMetadata"]!;
        Assert.Equal(units * 0.0004m, (decimal?)metadata["gateway"]?["cost"]);
        Assert.Equal(served, (string?)metadata["layaai"]!["model"]);
        Assert.Equal(25, (int?)metadata["layaai"]!["timing"]!["infer_ms"]);
        Assert.Equal("key", (string?)metadata["layaai"]!["billing"]!["mode"]);
        Assert.Equal(tokens, result["usage"]?[sdk ? "inputTokens" : "input_tokens"]?.ToString() ?? "null");
        Assert.Equal(0.76, (double?)(sdk ? result["answers"]!["x"] : result["answers"]![0])!["probability"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hal_preserves_decisions_tracking_and_native_fields_without_cost(bool sdk)
    {
        await using var host = await Start(_ =>
        {
            var raw = """
                {"model":"THX-01","answers":{
                  "route":{"type":"choice","choice":"billing","probabilities":{"billing":0.71,"refund":0.29},"confidence":0.3554},
                  "level":{"type":"score","score":1.5046,"legend":{"0":"minor","1":"moderate","2":"critical"},"probabilities":{"0":0.176,"1":0.1434,"2":0.6806}},
                  "urgent":{"type":"noul","noul":0.9664,"confidence":0.9664}},
                 "usage":{"input_tokens":165,"output_tokens":0},"detected":{"language":"az","script":"latin"},"latency_ms":22.94}
                """;
            var reply = FixtureHost.Json(sdk ? raw : raw.Replace("billing", "option-0").Replace("refund", "option-1"));
            reply.Headers.Add("X-Request-ID", "hal-r1");
            return reply;
        });
        using var response = await host.PostAsync(sdk ? "/api/decisions" : "/v1/decisions", sdk ? """
            {"model":"halx/thx-01","state":[{"type":"json","value":{"ticket":7}}],"questions":{
             "route":{"type":"choice","instructions":"Team?","criteria":{"billing":"Payment","refund":"Return"}},
             "level":{"type":"score","instructions":"Rate","criteria":["minor","moderate","critical"]},"urgent":{"type":"boolean","instructions":"Urgent?"}}}
            """ : """
            {"model":"halx/thx-01","input":"ticket","questions":[{"name":"route","type":"choice","instructions":"Team?","choices":[{"value":"billing"},{"value":"refund"}]},
             {"name":"level","type":"score","instructions":"Rate","levels":[{"label":"minor"},{"label":"moderate"},{"label":"critical"}]},
             {"name":"urgent","type":"predicate","instructions":"Urgent?"}]}
            """, Hal);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.hal-x.ai", "/v1/systemone"), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Hal.Item2, sent.Headers["Authorization"]);
        Assert.Equal("thx-01", (string?)sent.Body!["model"]);
        Assert.Equal("Team?", (string?)sent.Body["questions"]!["route"]!["instructions"]);
        var answers = result["answers"]!;
        Assert.Equal("billing", (string?)(sdk ? answers["route"] : answers[0])!["choice"]);
        Assert.Equal(1.5046, (double?)(sdk ? answers["level"] : answers[1])!["score"]);
        Assert.Equal(0.9664, (double?)(sdk ? answers["urgent"] : answers[2])!["probability"]);
        if (sdk)
        {
            Assert.Equal("hal-r1", (string?)result["response"]!["id"]);
            Assert.Equal(0.6806, (double?)answers["level"]!["probabilities"]!["2"]);
        }
        else
        {
            Assert.Equal("hal-r1", Assert.Single(response.Headers.GetValues("X-Request-ID")));
            Assert.Equal(0.3554, (double?)answers[0]!["confidence"]);
            Assert.Equal(0.71, (double?)answers[0]!["probabilities"]![0]!["probability"]);
        }
        var native = result["providerMetadata"]!["halx"]!;
        Assert.Equal("critical", (string?)native["answers"]!["level"]!["legend"]!["2"]);
        Assert.Equal("az", (string?)native["detected"]!["language"]);
        Assert.Equal(22.94, (double?)native["latency_ms"]);
        Assert.Equal(165, (int?)native["usage"]!["input_tokens"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Diarization_preserves_repeated_names_segments_and_duration(bool sdk)
    {
        await using var host = await Start(_ => FixtureHost.Json(Diarized));
        using var form = new MultipartFormDataContent
        {
            { new StringContent(AudioModel), "model" }, { new ByteArrayContent([1, 2, 3]), "file", "call.wav" },
            { new StringContent("diarized_json"), "response_format" }, { new StringContent("false"), "prettify" },
            { new StringContent("Agent"), "known_speaker_names[]" }, { new StringContent("Client"), "known_speaker_names[]" }
        };
        using var response = sdk ? await host.PostAsync("/api/transcriptions", """
            {"model":"freedomspeech/freedomspeech","audio":"AQID","mediaType":"audio/wav","providerOptions":{"freedomspeech":{
             "response_format":"diarized_json","prettify":false,"known_speaker_names":["Agent","Client"]}}}
            """, Freedom) : await host.PostFormAsync("/v1/audio/transcriptions", form, Freedom);
        var result = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.freedomspeech.kz", "/v1/audio/transcriptions"), (sent.Host, sent.Path));
        Assert.Equal(Freedom.Item2, sent.Headers["X-API-Key"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        var wire = sent.RawBody!.Replace("\"", "");
        Assert.DoesNotContain("name=model", wire);
        Assert.Equal(3, wire.Split("name=known_speaker_names[]").Length);
        Assert.Contains("Agent", wire);
        Assert.Contains("Client", wire);
        Assert.Contains("diarized_json", wire);
        Assert.Contains("false", wire);
        var native = sdk ? result["providerMetadata"]!["freedomspeech"]! : result;
        Assert.Equal(12.5, (double?)native["duration"]);
        Assert.Equal(3.2, (double?)native["processingTime"]);
        Assert.Equal("Agent", (string?)native["segments"]![0]!["speaker"]);
        Assert.Equal("seg_001", (string?)native["segments"]![0]!["id"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
        if (!sdk) return;
        Assert.Equal(1.128, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Equal(3.512, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Equal(12.5, (double?)result["usage"]!["duration"]);
        Assert.Null(result["words"]);
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"freedomspeech/freedomspeech","messages":[{"role":"user","id":"u","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}""")]
    [InlineData("/v1/chat/completions", """{"model":"freedomspeech/freedomspeech","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}""")]
    [InlineData("/v1/responses", """{"model":"freedomspeech/freedomspeech","input":[{"role":"user","type":"message","content":[{"type":"input_file","filename":"clip.wav","file_data":"data:audio/wav;base64,AQID"}]}]}""")]
    [InlineData("/v1/messages", """{"model":"freedomspeech/freedomspeech","max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"audio/wav","data":"AQID"}}]}]}""")]
    public async Task Chat_with_audio_selects_plain_transcription(string path, string request)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"text":"sample transcript","duration":3.25,"processingTime":1,"language":"en"}"""));
        using var response = await host.PostAsync(path, request, Freedom);
        var output = await GatewayTests.Success(response);
        Assert.Contains("sample transcript", output);
        if (path == "/api/chat") Assert.Contains("transcribe_audio", output);
        Assert.DoesNotContain("\"cost\":", output);
        Assert.Equal("/v1/audio/transcriptions", Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"freedomspeech/freedomspeech","messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"Hi"}]}],"providerMetadata":{"freedomspeech":{"voice":"tomiris","emotion":"happy","language":"en"}}}""")]
    [InlineData("/api/speech", """{"model":"freedomspeech/freedomspeech/tomiris","text":"Hi","language":"en","providerOptions":{"freedomspeech":{"emotion":"happy"}}}""")]
    [InlineData("/v1/audio/speech", """{"model":"freedomspeech/freedomspeech","input":"Hi","voice":"tomiris","language":"en","emotion":"happy","response_format":"wav"}""")]
    public async Task Speech_sends_only_native_fields_and_returns_wav(string path, string request)
    {
        var wav = Convert.FromBase64String("UklGRiYAAABXQVZFZm10IBAAAAABAAEAwF0AAIC7AAACABAAZGF0YQIAAAAAAA==");
        await using var host = await Start(_ => new() { Content = new ByteArrayContent(wav) { Headers = { ContentType = new("audio/wav") } } });
        using var response = await host.PostAsync(path, request, Freedom);
        if (path == "/v1/audio/speech")
        {
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(wav, await response.Content.ReadAsByteArrayAsync());
        }
        else
        {
            var output = await GatewayTests.Success(response);
            if (path == "/api/chat") Assert.Contains("synthesize_speech", output);
            Assert.Contains(Convert.ToBase64String(wav), output);
            Assert.DoesNotContain("\"cost\":", output);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.freedomspeech.kz", "/v1/audio/speech"), (sent.Host, sent.Path));
        Assert.Equal(Freedom.Item2, sent.Headers["X-API-Key"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"input":"Hi","voice":"tomiris","language":"en","emotion":"happy"}"""), sent.Body));
    }

    [Fact]
    public async Task Denied_hal_grant_does_not_retry_or_expose_the_key()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"message":"access denied: hal_fixture"}""", HttpStatusCode.Forbidden));
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"halx/thx-01","input":"test","questions":[{"type":"predicate","instructions":"OK?"}]}
            """, Hal);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(Hal.Item2, await response.Content.ReadAsStringAsync());
        Assert.Equal("/v1/systemone", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Speech_length_limit_and_optional_fields_apply_to_custom_voices()
    {
        await using var host = await Start(_ => new() { Content = new ByteArrayContent([1, 2]) { Headers = { ContentType = new("audio/wav") } } });
        var body = new JsonObject { ["model"] = AudioModel + "/call_center_alua", ["input"] = new string('a', 2001) };
        using var invalid = await host.PostAsync("/v1/audio/speech", body.ToJsonString(), Freedom);
        Assert.InRange((int)invalid.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
        body["input"] = new string('a', 2000);
        using var valid = await host.PostAsync("/v1/audio/speech", body.ToJsonString(), Freedom);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var sent = Assert.Single(host.Requests).Body!.AsObject();
        Assert.Equal(2, sent.Count);
        Assert.Equal("call_center_alua", (string?)sent["voice"]);
        Assert.Equal(2000, sent["input"]!.ToString().Length);
    }

    [Theory]
    [InlineData("/api/decisions", """{"model":"layaai/jev-latest","state":[{"type":"text","text":"test"}],"questions":{"x":{"type":"boolean","instructions":"OK?"}}}""")]
    [InlineData("/v1/decisions", """{"model":"halx/other","input":"test","questions":[{"type":"predicate","instructions":"OK?"}]}""")]
    [InlineData("/v1/audio/speech", """{"model":"freedomspeech/freedomspeech-flash","input":"Hi","voice":"tomiris"}""")]
    [InlineData("/v1/audio/speech", """{"model":"freedomspeech/freedomspeech","input":"Hi"}""")]
    [InlineData("/v1/audio/speech", """{"model":"freedomspeech/freedomspeech","input":"Hi","voice":"taymas","emotion":"happy"}""")]
    [InlineData("/v1/audio/speech", """{"model":"freedomspeech/freedomspeech","input":"Hi","voice":"tomiris","response_format":"mp3"}""")]
    [InlineData("/api/transcriptions", """{"model":"freedomspeech/freedomspeech","audio":"AQID","mediaType":"audio/wav","providerOptions":{"freedomspeech":{"known_speaker_names":["a","b","c","d","e"]}}}""")]
    public async Task Invalid_requests_do_not_reach_inference(string path, string request)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync(path, request, Laya, Hal, Freedom);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }
}
