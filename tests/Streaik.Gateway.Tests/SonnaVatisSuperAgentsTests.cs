using System.Net;
using System.Text.Json.Nodes;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public class SonnaVatisSuperAgentsTests
{
    private static readonly (string, string) Sonna = ("X-SonnaLabs-Key", "sona_sk_fixture");
    private static readonly (string, string) Vatis = ("X-VatisTech-Key", "vatis_sk_fixture");
    private static readonly (string, string) Super = ("X-SuperAgentsLabs-Key", "super-secret-fixture");
    private const string Voices = """{"voices":[{"id":"a","provider":"ElevenLabs"},{"id":"b","provider":"ElevenLabs"},{"id":"h","provider":"HeyGen"}]}""";
    private const string Signed = "wss://api.superagentslabs.co/v1/convai/conversation?agent_id=agent_a&signature=test%2Bfixture";
    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_uses_the_workspaces_models_including_heygen_and_paged_agents()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/api/v1/tts/models" => Json("""{"models":[{"id":"eleven-v3","provider":"ElevenLabs"},{"id":"heygen-voice","provider":"HeyGen"}]}"""),
            "/api/v1/tts/voices?include=heygen" => Json(Voices),
            "/v1/models" when r.Host == "api.eu.vatis.tech" => Json("""{"models":[{"id":"vatis_ro_v9_realtime","mode":"realtime","languages":["ro"]}]}"""),
            "/v1/models" => Json("""[{"model_id":"voice1","languages":[]}]"""),
            "/v1/voices" => Json("""{"voices":[{"voice_id":"dora","name":"Dora"}]}"""),
            "/v1/pricing" => Json("""{"stt":[{"model_id":"voz-whisper-small","alias":["scribe_v2_realtime"]}]}"""),
            "/v1/convai/agents?page_size=100" => Json("""{"agents":[{"agent_id":"agent_a"}],"has_more":true,"next_cursor":"a+b"}"""),
            "/v1/convai/agents?page_size=100&cursor=a%2Bb" => Json("""{"agents":[{"agent_id":"agent_b"}],"has_more":false}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var response = await host.GetAsync("/v1/models", Sonna, Vatis, Super);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Contains("voice", models["sonnalabs/heygen-voice/h"]!["tags"]!.ToJsonString());
        Assert.False(models.ContainsKey("sonnalabs/eleven-v3/h"));
        Assert.Contains("realtime", models["vatistech/vatis_ro_v9_realtime"]!["tags"]!.ToJsonString());
        Assert.False(models.ContainsKey("vatistech/vatis_ro_v9"));
        Assert.True(models.ContainsKey("superagentslabs/voice1/dora"));
        Assert.True(models.ContainsKey("superagentslabs/stt/voz-whisper-small"));
        Assert.Contains("agent", models["superagentslabs/agents/agent_b"]!["tags"]!.ToJsonString());
        Assert.DoesNotContain("scribe_v2_realtime", string.Join(',', models.Keys));
    }

    [Fact]
    public async Task Sonna_validates_every_voice_and_isolates_the_audio_download()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/api/v1/tts/voices?include=heygen" => Json(Voices),
            "/api/v1/tts/synthesize" or "/api/v1/tts/synthesize-dialogue" => Json("""{"url":"https://cdn.sonnalabs.app/audio.mp3?sig=private"}"""),
            "/audio.mp3?sig=private" => Audio(),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"sonnalabs/heygen-voice/h","input":"Hello"}""", Sonna);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var body = host.Requests.Single(r => r.Method == "POST").Body!;
        Assert.Equal("heygen-voice", (string?)body["ttsModel"]);
        Assert.Equal("h", (string?)body["voice"]);
        const string dialogue = """{"model":"sonnalabs/eleven-v3/text-to-dialogue","text":"dialogue","providerOptions":{"sonnalabs":{"turns":[{"voice":"a","text":"First"},{"voice":"b","text":"Second"}]}}}""";
        using var rendered = await host.PostAsync("/api/speech", dialogue, Sonna);
        Assert.DoesNotContain("sig=private", await GatewayTests.Success(rendered));
        Assert.Equal("Second", (string?)host.Requests.Single(r => r.Path.EndsWith("-dialogue")).Body!["turns"]![1]!["text"]);
        using var bad = await host.PostAsync("/api/speech", dialogue.Replace("\"b\"", "\"h\""), Sonna);
        Assert.False(bad.IsSuccessStatusCode);
        using var mismatch = await host.PostAsync("/v1/audio/speech", """{"model":"sonnalabs/eleven-v3","input":"Hi","voice":"h"}""", Sonna);
        Assert.False(mismatch.IsSuccessStatusCode);
        Assert.Equal(2, host.Requests.Count(r => r.Method == "POST"));
        foreach (var r in host.Requests)
            if (r.Host == "cdn.sonnalabs.app") Assert.DoesNotContain(r.Headers, p => p.Key == "Authorization" || p.Value.Contains(Sonna.Item2));
            else Assert.Equal("Bearer " + Sonna.Item2, r.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("google-wavenet", "voice", 0)]
    [InlineData("google-neural2", "voice", 1)]
    public async Task Sonna_checks_google_engine_and_rejects_an_untrusted_download(string model, string voice, int calls)
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/api/v1/tts/voices?include=heygen" => Json("""{"voices":[{"id":"voice","provider":"Google Cloud","metadata":{"supported_models":["google-neural2"]}}]}"""),
            "/api/v1/tts/synthesize" => Json("""{"url":"https://cdn.sonnalabs.app.evil.invalid/audio.mp3"}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var response = await host.PostAsync("/v1/audio/speech", $$"""{"model":"sonnalabs/{{model}}","voice":"{{voice}}","input":"Hello"}""", Sonna);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(calls, host.Requests.Count(r => r.Method == "POST"));
        Assert.All(host.Requests, r => Assert.Equal("api.sonnalabs.app", r.Host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vatis_respects_the_poll_deadline_and_never_deletes_a_rejected_upload(bool accepted)
    {
        await using var host = await StartAsync(r => r.Method switch
        {
            "POST" => Json("""{"id":"tr_fixture","status":"queued"}""", accepted ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest),
            "GET" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.FromHours(1)) } },
            "DELETE" => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"vatistech/vatis_ro_v9","audio":"AQID","mediaType":"audio/wav"}""", Vatis);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(accepted ? new[] { "POST", "GET", "DELETE" } : new[] { "POST" }, host.Requests.Select(r => r.Method));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Vatis_polls_then_deletes_only_the_created_transcript(bool success)
    {
        int polls = 0;
        await using var host = await StartAsync(r => (r.Method, r.Path) switch
        {
            ("POST", "/v1/speech-to-text") => Json("""{"id":"tr_new","status":"queued"}""", HttpStatusCode.Accepted),
            ("GET", "/v1/transcripts/tr_new") when ++polls == 1 => new(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new(TimeSpan.Zero) } },
            ("GET", "/v1/transcripts/tr_new") => Json(success ? """{"id":"tr_new","status":"completed","text":"Hi","language_code":"ro","duration_s":2.1,"words":[{"text":"Hi","start":0.2,"end":1.1,"confidence":0.9,"speaker":"speaker_0"}],"segments":[{"text":"Hi","start":0.2,"end":1.1,"speaker":"speaker_0"}]}""" : """{"id":"tr_new","status":"failed"}"""),
            ("DELETE", "/v1/transcripts/tr_new") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"vatistech/vatis_ro_v9","audio":"AQID","mediaType":"audio/wav","providerOptions":{"vatistech":{"id":"tr_old","diarize":true,"improve_model":true}}}
            """, Vatis);
        if (success)
        {
            var result = await Read(response);
            Assert.Equal(0.2, (double?)result["segments"]![0]!["startSecond"]);
            Assert.Equal("speaker_0", (string?)result["providerMetadata"]!["vatistech"]!["words"]![0]!["speaker"]);
        }
        else Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(new[] { "POST", "GET", "GET", "DELETE" }, host.Requests.Select(r => r.Method));
        var raw = host.Requests.First().RawBody!;
        Assert.DoesNotContain("tr_old", raw);
        Assert.Contains("diarize", raw);
        Assert.Contains("false", raw);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Vatis.Item2, r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Broker_returns_only_ephemeral_credentials_and_refuses_standalone_super_agents_audio()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/tokens" => Json($$"""{"type":"realtime","token":"vatis_tk_fixture","expires_at":"{{DateTimeOffset.UtcNow.AddMinutes(15):O}}"}"""),
            "/v1/convai/conversation/get-signed-url?agent_id=agent_a" => Json($$"""{"signed_url":"{{Signed}}"}"""),
            _ => Json("""{"signed_url":"wss://other.invalid/?agent_id=bad&signature=abc"}""")
        }, sonnaVatisSuperAgents: true);
        using var token = await host.PostAsync("/api/realtime/token/vatistech/vatis_ro_v9_realtime", "{}", Vatis);
        Assert.True(token.Headers.CacheControl!.NoStore);
        var data = await Read(token);
        Assert.Equal("vatis_tk_fixture", (string?)data["token"]);
        Assert.DoesNotContain(Vatis.Item2, data.ToJsonString());
        Assert.Equal("{\"type\":\"realtime\"}", host.Requests.Single().Body!.ToJsonString());
        using var agent = await host.PostAsync("/api/realtime/token/superagentslabs/agents/agent_a", "{}", Super);
        Assert.Equal(Signed, (string?)(await Read(agent))["token"]);
        foreach (var model in new[] { "scribe_v2_realtime", "voice1", "agents/bad" })
        {
            using var invalid = await host.PostAsync("/api/realtime/token/superagentslabs/" + model, "{}", Super);
            Assert.False(invalid.IsSuccessStatusCode);
            Assert.DoesNotContain(Super.Item2, await invalid.Content.ReadAsStringAsync());
        }
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Chat_uses_the_inline_media_tool_and_verbose_transcription_keeps_native_words()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/text-to-speech/dora?output_format=mp3_44100_128" => Audio(),
            "/v1/speech-to-text" => Json("""{"text":"hello","audio_duration_secs":2,"language_code":"en","words":[{"text":"hello","start":0.2,"end":1,"speaker_id":"speaker_1"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var chat = await host.PostAsync("/api/chat", """{"model":"superagentslabs/voice1/dora","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Super);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("AQID", wire);
        using var form = new MultipartFormDataContent { { new StringContent("superagentslabs/stt/voz-whisper-small"), "model" },
            { new StringContent("verbose_json"), "response_format" }, { new StringContent("word"), "timestamp_granularities[]" },
            { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav" } };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Super);
        var transcript = await Read(response);
        Assert.Equal("speaker_1", (string?)transcript["words"]![0]!["speaker_id"]);
        Assert.Equal(2, (double?)transcript["duration"]);
        Assert.Contains("timestamps_granularity", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task Super_agents_streams_http_audio_and_preserves_transcription_details()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/text-to-speech/dora/stream?output_format=mp3_44100_128" or "/v1/text-to-dialogue?output_format=mp3_44100_128"
                or "/v1/text-to-dialogue/stream?output_format=mp3_44100_128" => Audio(),
            "/v1/speech-to-text" => Json("""{"text":"hello","audio_duration_secs":2,"words":[{"text":"hello","start":0,"end":1,"speaker_id":"speaker_1"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, sonnaVatisSuperAgents: true);
        using var stream = await host.PostAsync("/api/speech/stream", """{"model":"superagentslabs/voice1/dora","text":[{"text":"Hi"}]}""", Super);
        Assert.Contains("AQID", await GatewayTests.Success(stream));
        Assert.Equal("voice1", (string?)host.Requests.Single().Body!["model_id"]);
        using var multi = await host.PostAsync("/api/speech/stream", """{"model":"superagentslabs/voice1/text-to-dialogue","text":[{"text":"Hi","voice":"dora"},{"text":"Hola","voice":"ana"}]}""", Super);
        Assert.Contains("AQID", await GatewayTests.Success(multi));
        Assert.Equal("ana", (string?)host.Requests.Last().Body!["inputs"]![1]!["voice_id"]);
        using var dialogue = await host.PostAsync("/v1/audio/speech", """{"model":"superagentslabs/voice1/text-to-dialogue","input":"dialogue","inputs":[{"voice_id":"dora","text":"Hello"}]}""", Super);
        Assert.Equal(new byte[] { 1, 2, 3 }, await dialogue.Content.ReadAsByteArrayAsync());
        using var file = await host.PostAsync("/api/transcriptions", """{"model":"superagentslabs/stt/voz-whisper-small","audio":"AQID","mediaType":"audio/wav"}""", Super);
        Assert.Equal("speaker_1", (string?)(await Read(file))["providerMetadata"]!["superagentslabs"]!["words"]![0]!["speaker_id"]);
        Assert.Contains("voz-whisper-small", host.Requests.Last().RawBody);
    }
}
