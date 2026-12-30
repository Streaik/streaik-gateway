using System.Buffers.Binary;
using System.Net;
using System.Text.Json.Nodes;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class FluenceMeetWaveSawtakTests
{
    private static readonly (string, string) Fluence = ("X-Fluence-Key", "fluence-fixture-secret");
    private static readonly (string, string) Meet = ("X-MeetWave-Key", "mwk_fixture_secret");
    private static readonly (string, string) Sawtak = ("X-SawtakArabi-Key", "sawtak-fixture-secret");
    private const string Models = """
        {"data":[{"id":"fluence/coder","protocols":["chat/completions","responses"]},
          {"id":"vendor/embed","output_modalities":["embeddings"]},{"id":"typesafe/jev"},{"id":"cloudflare/clairic"},
          {"id":"xerj/xerj-reader-1"},{"id":"vendor/image","endpoints":["images/edits","images/generations"]},
          {"id":"vendor/speech","output_modalities":["speech"],"voices":["Sam"]},
          {"id":"vendor/stt","endpoints":["audio/transcriptions"]},{"id":"vendor/video","output_modalities":["video"]},
          {"id":"vendor/music","endpoints":["audio/music"]}]}
        """;
    private const string Job = """
        {"id":"tr_audio","status":"completed","billing":{"cost_usd":"0.000445"},"features":{"speakers":"done"},
        "transcript":{"text":"hi","duration":1.2,"language":"en","segments":[{"text":"hi","speaker":"Anna","start":0,"end":1,
        "words":[{"text":"hi","start":0,"end":1}]}]}}
        """;
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Key_scoped_discovery_preserves_profiles_modalities_and_ready_voices()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/models?output_modalities=all" => Json(Models),
            "/v1/voices?limit=100" => Json("""{"data":[{"id":"bad","status":"processing"}],"has_more":true,"next_cursor":"a+b"}"""),
            "/v1/voices?limit=100&after=a%2Bb" => Json("""{"data":[{"id":"voice1","name":"Amal","status":"ready"}],"has_more":false}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Fluence, Meet, Sawtak);
        var rows = (await Read(response))["data"]!.AsArray().Select(x => (string)x!["id"]!).ToArray();
        foreach (var id in new[] { "fluence/fluence/coder", "fluence/typesafe/jev", "fluence/cloudflare/clairic", "fluence/xerj/xerj-reader-1",
            "fluence/vendor/music", "fluence/vendor/video", "fluence/vendor/embed", "fluence/vendor/speech/Sam", "fluence/vendor/image", "fluence/vendor/stt",
            "meetwave/batch", "meetwave/realtime/it", "sawtakarabi/arabic-tts-1/voice1" }) Assert.Contains(id, rows);
        Assert.DoesNotContain("sawtakarabi/arabic-tts-1/bad", rows);
    }

    [Fact]
    public async Task MeetWave_sends_raw_bytes_without_credentials_and_reads_final_receipt()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/uploads" => Json("""{"id":"up_1","method":"PUT","upload_url":"https://upload.meetwave.io/file?signature=abc%2Bdef"}"""),
            "/file?signature=abc%2Bdef" => new HttpResponseMessage(HttpStatusCode.OK),
            "/v1/transcriptions" => Json("""{"id":"tr_audio","status":"queued"}""", HttpStatusCode.Accepted),
            "/v1/transcriptions/tr_audio" => Json(Job),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"meetwave/batch","audio":"YWJj","mediaType":"video/mp4","providerOptions":{"meetwave":{"speakers":true,"speaker_names":true}}}
            """, Meet);
        var result = await Read(response);
        Assert.Equal(0.000445m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("Anna", (string?)result["providerMetadata"]!["meetwave"]!["transcript"]!["segments"]![0]!["speaker"]);
        var put = Assert.Single(host.Requests, r => r.Method == "PUT");
        Assert.Equal("abc", put.RawBody);
        Assert.False(put.Headers.ContainsKey("Authorization"));
        var create = Assert.Single(host.Requests, r => r.Path == "/v1/transcriptions");
        Assert.Equal("up_1", create.Headers["Idempotency-Key"]);
        Assert.True((bool)create.Body!["speaker_names"]!);
    }

    [Fact]
    public async Task MeetWave_stream_brokers_a_ticket_and_retrieves_the_authoritative_transcript_without_upload()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/stream/tokens" => Json("""{"token":"mwst_test","expires_in":60,"extra":"mwk_fixture_secret"}"""),
            "/v1/transcriptions/tr_audio" => Json(Job),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/realtime/token/meetwave/realtime/en", "{}", Meet);
        var lease = await Read(response);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("mwst_test", (string?)lease["token"]);
        Assert.DoesNotContain(Meet.Item2, lease.ToJsonString());
        using var result = await host.PostAsync("/api/transcriptions", """
            {"model":"meetwave/realtime/en","audio":"","providerOptions":{"meetwave":{"transcript_id":"tr_audio"}}}
            """, Meet);
        Assert.Equal("hi", (string?)(await Read(result))["text"]);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Meet.Item2, r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public async Task Sawtak_finalizes_only_verified_wav_and_preserves_false_and_zero(int expected)
    {
        var bytes = new byte[48];
        "RIFF"u8.CopyTo(bytes); "WAVE"u8.CopyTo(bytes.AsSpan(8)); "data"u8.CopyTo(bytes.AsSpan(36));
        bytes.AsSpan(4,4).Fill(255); bytes.AsSpan(40,4).Fill(255);
        await using var host = await StartAsync(r =>
        {
            if (r.Path == "/v1/operations/op_1") return Json($$"""{"id":"op_1","state":"terminal","outcome":"completed","completion_bytes":{{expected}},"charged_micros":1234}""");
            Assert.Equal("/v1/audio/speech", r.Path);
            Assert.False((bool)r.Body!["normalize_text"]!);
            Assert.Equal(0, (int)r.Body["cfg_value"]!);
            Assert.Equal("voice1", (string?)r.Body["voice"]);
            var audio = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SplitStream(bytes)) };
            audio.Content.Headers.ContentType = new("audio/wav");
            audio.Headers.Add("X-Request-Id", "op_1"); audio.Headers.Add("X-Sample-Rate", "24000");
            return audio;
        }, fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"sawtakarabi/arabic-tts-1/voice1","text":"مرحبا","outputFormat":"wav","providerOptions":{"sawtakarabi":{"normalize_text":false,"cfg_value":0}}}
            """, Sawtak);
        if (expected != 4) { Assert.False(response.IsSuccessStatusCode); return; }
        var result = await Read(response);
        Assert.Equal(0.001234m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        var wav = Convert.FromBase64String((string)result["audio"]!["base64"]!);
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    private sealed class SplitStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], ct);
    }

    [Fact]
    public async Task Sawtak_stream_reassembles_pcm_and_settles_after_eof()
    {
        await using var host = await StartAsync(r =>
        {
            if (r.Path == "/v1/operations/op_pcm") return Json("""{"id":"op_pcm","state":"terminal","outcome":"completed","completion_bytes":4,"charged_micros":1000}""");
            Assert.Equal("pcm", (string?)r.Body!["response_format"]);
            var audio = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SplitStream([1,2,3,4])) };
            audio.Content.Headers.ContentType = new("audio/pcm");
            audio.Headers.Add("X-Request-Id", "op_pcm"); audio.Headers.Add("X-Sample-Rate", "16000");
            return audio;
        }, fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"sawtakarabi/arabic-tts-1","voice":"voice1","text":[{"text":"مرحبا"}],"outputFormat":{"type":"pcm","rate":16000}}
            """, Sawtak);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQIDBA==", wire);
        Assert.Contains("\"rate\":16000", wire);
        Assert.Contains("\"cost\":0.001", wire);
    }

    [Fact]
    public async Task Fluence_keeps_native_chat_tail_and_messages_auth()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/models?output_modalities=all" => Json(Models),
            "/v1/chat/completions" => Sse(
                """{"id":"msg","model":"vendor/llm","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
                """{"id":"msg","model":"vendor/llm","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12},"fluence":{"billing":{"status":"settled","charged_usd":"0.012"}}}""", "[DONE]"),
            "/v1/messages" => Json("""{"type":"message","id":"msg_1","model":"vendor/llm","role":"assistant","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":2,"output_tokens":1}}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"fluence/fluence/coder","messages":[{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true}}
            """, Fluence);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("\"cost\":0.012", wire);
        Assert.Contains("charged_usd", wire);
        Assert.Equal("fluence/coder", (string?)host.Requests.Single(r => r.Path == "/v1/chat/completions").Body!["model"]);
        using var message = await host.PostAsync("/v1/messages", """
            {"model":"fluence/vendor/llm","max_tokens":32,"messages":[{"role":"user","content":"hi"}]}
            """, Fluence);
        await GatewayTests.Success(message);
        var headers = host.Requests.Single(r => r.Path == "/v1/messages").Headers;
        Assert.Equal(Fluence.Item2, headers["x-api-key"]);
        Assert.Equal("2023-06-01", headers["anthropic-version"]);
        Assert.False(headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Fluence_uses_SystemOne_for_jev_and_native_images_for_edits()
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/systemone" => Json("""{"model":"typesafe/jev","answers":{"flag":{"type":"noul","noul":0.75}},"fluence":{"billing":{"status":"settled","charged_usd":"0.004"}}}"""),
            "/v1/images/edits" => Json("""{"created":1,"data":[{"b64_json":"AQID","media_type":"image/png"}],"output_format":"png","fluence":{"billing":{"status":"pending","pending_usd":"1"}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var decision = await host.PostAsync("/api/decisions", """
            {"model":"fluence/typesafe/jev","state":[{"type":"text","text":"test"}],"questions":{"flag":{"type":"boolean","instructions":"Present?"}}}
            """, Fluence);
        Assert.Equal(0.004m, (decimal?)(await Read(decision))["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("noul", (string?)host.Requests.Single().Body!["questions"]!["flag"]!["type"]);
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"fluence/vendor/image","prompt":"change","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Fluence);
        var result = await Read(edit);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.DoesNotContain("\"cost\"", result.ToJsonString());
    }

    [Theory]
    [InlineData("settled", true)]
    [InlineData("pending", false)]
    public async Task Fluence_music_returns_both_tracks_and_no_pending_cost(string status, bool charged)
    {
        await using var host = await StartAsync(r => r.Path switch
        {
            "/v1/models?output_modalities=all" => Json(Models),
            "/v1/audio/music" => Json("{\"data\":[{\"b64_json\":\"YWJj\",\"media_type\":\"audio/mpeg\"},{\"b64_json\":\"ZGVm\",\"media_type\":\"audio/mpeg\"}],\"fluence\":{\"billing\":{\"status\":\"" + status + "\",\"charged_usd\":\"0.042\"}}}"),
            _ => throw new InvalidOperationException(r.Path)
        }, fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"fluence/vendor/music","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"instrumental"}]}]}
            """, Fluence);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("YWJj", wire); Assert.Contains("ZGVm", wire);
        Assert.Equal(charged, wire.Contains("\"cost\":0.042", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fluence_uses_native_reader_fields_and_retains_evidence()
    {
        await using var host = await StartAsync(r => r.Path == "/v1/systemone"
            ? Json("""{"answers":{"amount":{"value":42,"confidence":0.9,"evidence":[{"start":0,"end":2}]},"name":{"value":null,"status":"absent"}}}""")
            : throw new InvalidOperationException(r.Path), fluenceMeetWaveSawtak: true);
        using var response = await host.PostAsync("/api/extractions", """
            {"model":"fluence/xerj/xerj-reader-1","state":[{"type":"text","text":"42"}],"fields":{"amount":{"type":"number"},"name":{"type":"text"}}}
            """, Fluence);
        var result = await Read(response);
        Assert.Equal("42", (string?)host.Requests.Single().Body!["state"]);
        Assert.Equal(42, (double?)result["answers"]!["amount"]!["value"]);
        Assert.Null(result["answers"]!["name"]!["value"]);
        Assert.Contains("evidence", result["providerMetadata"]!["fluence"]!.ToJsonString());
    }
}
