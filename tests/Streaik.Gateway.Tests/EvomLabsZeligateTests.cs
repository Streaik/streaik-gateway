using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class EvomLabsZeligateTests
{
    private static readonly (string, string) Evom = ("x-evomlabs-key", "vc_ak_live_fixture");
    private static readonly (string, string) Zeli = ("x-zeligate-key", "zsk_live_fixture");
    private const string EvomTokenBody = """{"sessionConfig":{"providerOptions":{"evomlabs":{"text_length":5,"voice_id":"voice-1"}}}}""";
    private const string EvomTranscriptionBody = """{"model":"evomlabs/loli-2.0","audio":"AQIDBA==","mediaType":"audio/wav"}""";

    [Fact]
    public async Task Discovery_offers_Evom_speech_and_recorded_transcription_with_one_account_key()
    {
        await using var host = await Start(request => request.Path == "/v1/models" && request.Host == "voice.zeligate.com"
            ? FixtureHost.Json("""[{"model_id":"zeli-turbo","name":"Zeli Turbo"}]""") : throw new InvalidOperationException(request.Path));
        using var response = await host.GetAsync("/v1/models", Evom, Zeli);
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        JsonNode Entry(string id) => catalog.Single(item => (string?)item?["id"] == id)!;
        Assert.Equal("transcription", (string?)Entry("evomlabs/loli-2.0")["type"]);
        Assert.DoesNotContain("realtime", Entry("evomlabs/loli-2.0")["tags"]?.ToJsonString() ?? "");
        Assert.Equal("speech", (string?)Entry("evomlabs/loly-3.5")["type"]);
        Assert.Contains("realtime", Entry("evomlabs/loly-3.5")["tags"]!.ToJsonString());
        Assert.Contains("realtime", Entry("zeligate/zeli-turbo")["tags"]!.ToJsonString());
    }

    [Theory]
    [InlineData("vc_sk_live_fixture", "evomlabs/loly-3.5")]
    [InlineData("stt_sk_live_fixture", "evomlabs/loli-2.0")]
    public async Task Discovery_keeps_scoped_Evom_keys_working_in_the_standard_slot(string key, string model)
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var response = await host.GetAsync("/v1/models", (Evom.Item1, key));
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Equal(model, (string?)Assert.Single(catalog)?["id"]);
    }

    [Fact]
    public async Task Legacy_Evom_STT_header_does_not_authorize_discovery_or_transcription()
    {
        var legacy = ("x-evomlabs-stt-key", "stt_sk_live_fixture");
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var models = await host.GetAsync("/v1/models", legacy);
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(models))!["data"]!.AsArray());
        using var transcription = await host.PostAsync("/api/transcriptions", EvomTranscriptionBody, legacy);
        Assert.Equal(HttpStatusCode.Unauthorized, transcription.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Only_short_lived_tts_credentials_leave_the_gateway()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/tts/stream-token" => FixtureHost.Json("""{"ok":true,"data":{"stream_token":"short-fixture","ws_url":"wss://studio.evomlabs.com/ws/tts/stream","max_length":5,"chars_deducted":5,"expires_in":60}}"""),
            "/v1/tokens/ephemeral" => FixtureHost.Json($$"""{"token":"zsk_temp_fixture","scope":"tts","expires_at":{{DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds()}}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var evom = await host.PostAsync("/api/realtime/token/evomlabs/loly-3.5", EvomTokenBody, Evom);
        var evomWire = await GatewayTests.Success(evom);
        Assert.Contains("short-fixture", evomWire);
        Assert.DoesNotContain(Evom.Item2, evomWire);
        Assert.True(evom.Headers.CacheControl?.NoStore);
        using var zeli = await host.PostAsync("/api/realtime/token/zeligate/zeli-turbo",
            """{"sessionConfig":{"providerOptions":{"zeligate":{"voice_id":"custom-1","ttl_seconds":60}}}}""", Zeli);
        var zeliWire = await GatewayTests.Success(zeli);
        Assert.Contains("wss://voice.zeligate.com/v1/text-to-speech/custom-1/stream-input", zeliWire);
        Assert.Contains("zsk_temp_fixture", zeliWire);
        Assert.DoesNotContain(Zeli.Item2, zeliWire);
        Assert.True(zeli.Headers.CacheControl?.NoStore);
        using var stt = await host.PostAsync("/api/realtime/token/evomlabs/loli-2.0", "{}", Evom);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stt.StatusCode);
        Assert.Equal(2, host.Requests.Count);
        var tts = host.Requests.First();
        Assert.Equal("Bearer " + Evom.Item2, tts.Headers["Authorization"]);
        Assert.Equal(5, (int?)tts.Body!["text_length"]);
        Assert.Equal("voice-1", (string?)tts.Body["voice_id"]);
        Assert.Equal(60, (int?)host.Requests.Last().Body!["ttl_seconds"]);
        Assert.Null(host.Requests.Last().Body!["voice_id"]);
    }

    [Theory]
    [InlineData("wss://other.invalid/ws/tts/stream", "fixture")]
    [InlineData("wss://studio.evomlabs.com/ws/tts/stream", "vc_sk_live_fixture")]
    [InlineData("wss://studio.evomlabs.com/ws/tts/stream", "vc_ak_live_other_fixture")]
    public async Task Rejects_untrusted_Evom_socket_URL_or_credential(string url, string value)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""{"ok":true,"data":{"stream_token":"{{{value}}}","ws_url":"{{{url}}}","max_length":5,"expires_in":60}}"""));
        using var response = await host.PostAsync("/api/realtime/token/evomlabs/loly-3.5", EvomTokenBody, Evom);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(value, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Speech_preserves_native_settings_and_streams_provider_audio()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/tts/bytes" => Audio("audio/mpeg", ("X-OriAgent-Chars-Deducted", "5")),
            "/api/v1/tts/sse" => Content("""
                event: start
                data: {"sample_rate":24000,"channels":1,"format":"pcm_s16le","encoding":"base64"}

                event: audio
                data: {"sequence":1,"audio":"AQI="}

                event: done
                data: {"chunks":1,"duration_ms":10,"elapsed_ms":20}
                """, "text/event-stream"),
            "/v1/text-to-speech/custom-1/stream?output_format=mp3_44100_128" => Audio("audio/mpeg", ("x-zeli-voice", "custom-1")),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var evom = await host.PostAsync("/api/speech", """{"model":"evomlabs/loly-3.5","text":"Hello","voice":"v1","providerOptions":{"evomlabs":{"cfg_value":0,"dit_steps":0}}}""", Evom);
        Assert.Contains("X-OriAgent-Chars-Deducted", await GatewayTests.Success(evom), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, (int?)host.Requests.First().Body!["dit_steps"]);
        Assert.Equal("v1", (string?)host.Requests.First().Body!["voice_id"]);
        using var evomStream = await host.PostAsync("/api/speech/stream", """{"model":"evomlabs/loly-3.5","text":[{"type":"text","text":"Hello"}]}""", Evom);
        var wire = await GatewayTests.Success(evomStream);
        Assert.Contains("audio/pcm", wire);
        Assert.Contains("24000", wire);
        Assert.Contains("elapsed_ms", wire);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + Evom.Item2, request.Headers["Authorization"]));
        using var zeli = await host.PostAsync("/api/speech/stream", """{"model":"zeligate/zeli-turbo","voice":"custom-1","speed":1.1,"text":[{"type":"text","text":"Hi"}],"providerOptions":{"zeligate":{"voice_settings":{"style":0.3}}}}""", Zeli);
        Assert.Contains("x-zeli-voice", await GatewayTests.Success(zeli));
        Assert.Equal(0.3, (double?)host.Requests.Last().Body!["voice_settings"]!["style"]);
        Assert.Equal(1.1, (double?)host.Requests.Last().Body!["voice_settings"]!["speed"]);
    }

    [Fact]
    public async Task Evom_transcription_uploads_audio_with_the_same_account_key_as_speech_and_preserves_the_final_transcript()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + Evom.Item2, request.Headers["Authorization"]);
            Assert.Contains("name=audio", request.RawBody!.Replace("\"", "", StringComparison.Ordinal));
            return request.Path switch
            {
                "/api/v1/stt/transcriptions" => FixtureHost.Json("""{"text":"hello","language":"en","duration_ms":1234,"provider":"loli-asr","model":"Loli 2.0"}"""),
                "/api/v1/stt/transcriptions?stream=true" => Content("""
                    {"type":"started","duration_seconds":1.234}
                    {"type":"chunk","text":"hello","combined_text":"hello","index":1}
                    {"type":"chunk","text":" world","combined_text":"hello world","index":2}
                    {"type":"final","text":"Hello world!","language":"en","latency_ms":100}
                    """, "application/x-ndjson"),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var batch = await host.PostAsync("/api/transcriptions", EvomTranscriptionBody, Evom);
        Assert.Contains("duration_ms", await GatewayTests.Success(batch));
        using var progressive = await host.PostAsync("/api/transcriptions/stream", """{"model":"evomlabs/loli-2.0","audio":"AQIDBA==","inputAudioFormat":{"type":"audio/wav"}}""", Evom);
        var result = await GatewayTests.Success(progressive);
        Assert.Contains("\"delta\":\" world\"", result);
        Assert.Contains("Hello world!", result);
        Assert.Contains("latency_ms", result);
    }

    [Fact]
    public async Task Hosted_Zeligate_HTTP_speech_still_works_when_token_minting_is_disabled()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tokens/ephemeral" => FixtureHost.Json("""{"detail":{"status":"not_supported","message":"Ephemeral tokens are not supported."}}""", HttpStatusCode.NotImplemented),
            "/v1/text-to-speech/zeli-voice-1?output_format=mp3_44100_128" => Audio("audio/mpeg", ("x-zeli-voice", "zeli-voice-1")),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var token = await host.PostAsync("/api/realtime/token/zeligate/zeli-turbo", "{}", Zeli);
        Assert.Equal(HttpStatusCode.NotImplemented, token.StatusCode);
        using var speech = await host.PostAsync("/api/speech", """{"model":"zeligate/zeli-turbo","text":"Hello"}""", Zeli);
        Assert.Contains("AQI=", await GatewayTests.Success(speech));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddEvomLabs().AddZeligate(), additionalHttpClients: ["evomlabs", "zeligate"]);

    private static HttpResponseMessage Content(string body, string type) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static HttpResponseMessage Audio(string type, (string Name, string Value) header)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) };
        response.Content.Headers.ContentType = new(type);
        response.Headers.Add(header.Name, header.Value);
        return response;
    }
}
