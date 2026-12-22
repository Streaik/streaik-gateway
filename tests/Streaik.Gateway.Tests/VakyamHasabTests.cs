using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class VakyamHasabTests
{
    private static readonly (string, string) Vakyam = ("x-vakyamai-key", "vak_live_fixture");
    private static readonly (string, string) Hasab = ("x-hasabai-key", "hasab-fixture-key");
    private const string Transcript = """
        {"success":true,"transcription":"hello","audio":{"id":4,"duration_in_seconds":2.5},"timestamp":[{"start":0,"end":2.5,"content":"hello","speaker":"Speaker 1"}],"translation":"target","summary":"summary","metadata":{"tokens_charged":6}}
        """;

    [Fact]
    public async Task Discovery_lists_only_native_language_voice_pairs_and_distinguishes_realtime()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/voices?group_by=language" => FixtureHost.Json("""{"ta-IN":[{"voice_name":"Archana","gender":"female"}],"hi-IN":[{"voice_name":"Priya"}]}"""),
            "/api/v1/tts/speakers" => FixtureHost.Json("""{"languages":{"amh":["Selam","Yared"],"eng":["Selam"]},"speakers":["Selam","Yared"],"total_speakers":2}"""),
            "/v1/tts/generate" => FixtureHost.Json("""{"audio":"AQIDBA==","format":"mp3","duration_seconds":1.2,"characters_used":4}"""),
            "/api/v1/tts/synthesize" => Audio("audio/wav"),
            _ => throw new InvalidOperationException(request.Path)
        }, vakyamHasab: true);
        using var unkeyed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unkeyed);
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Vakyam, Hasab);
        var catalog = (await Read(keyed))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("speech", (string?)catalog["vakyamai/raaga-v1/ta-IN/Archana"]!["type"]);
        Assert.Equal(new[] { "voice" }, Tags("vakyamai/raaga-v1/ta-IN/Archana"));
        Assert.Equal(new[] { "voice", "realtime" }, Tags("hasabai/tts/eng/Selam"));
        Assert.DoesNotContain("realtime", Tags("hasabai/stt/amh"));
        Assert.DoesNotContain("hasabai/tts/eng/Yared", catalog.Keys);

        using var vakyam = await host.PostAsync("/api/speech", """{"model":"vakyamai/raaga-v1/ta-IN/Archana","text":"test","providerOptions":{"vakyamai":{"sample_rate":24000,"speed":1.2}}}""", Vakyam);
        var speech = await Read(vakyam);
        Assert.Equal("AQIDBA==", (string?)speech["audio"]!["base64"]);
        Assert.Equal(4, (int?)speech["providerMetadata"]!["vakyamai"]!["response"]!["characters_used"]);
        using var hasab = await host.PostAsync("/v1/audio/speech", """{"model":"hasabai/tts/eng/Selam","input":"test","sample_rate":22500}""", Hasab);
        Assert.Equal(HttpStatusCode.OK, hasab.StatusCode);
        Assert.Equal("audio/wav", hasab.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await hasab.Content.ReadAsByteArrayAsync());

        var generate = Assert.Single(host.Requests, call => call.Path == "/v1/tts/generate");
        Assert.Equal("Bearer vak_live_fixture", generate.Headers["Authorization"]);
        Assert.Equal("raaga-v1", (string?)generate.Body!["model_id"]);
        Assert.Equal("ta-IN", (string?)generate.Body["language"]);
        Assert.Equal("Archana", (string?)generate.Body["voice"]);
        Assert.Equal(1.2, (double?)generate.Body["speed"]);
        var synthesize = Assert.Single(host.Requests, call => call.Path.EndsWith("/synthesize", StringComparison.Ordinal));
        Assert.Equal("Bearer hasab-fixture-key", synthesize.Headers["Authorization"]);
        Assert.Equal("Selam", (string?)synthesize.Body!["speaker_name"]);
        Assert.Equal("eng", (string?)synthesize.Body["language"]);
        Assert.Equal(22500, (int?)synthesize.Body["sample_rate"]);

        IEnumerable<string?> Tags(string id) => (catalog[id]!["tags"]?.AsArray() ?? []).Select(x => (string?)x);
    }

    [Fact]
    public async Task Vakyam_http_stream_uses_native_binary_route_and_preserves_credit_headers()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/tts/stream", request.Path);
            var response = Audio("application/octet-stream");
            response.Headers.Add("X-Characters-Used", "9");
            response.Headers.Add("X-Audio-Duration-Seconds", "1.8");
            response.Headers.Add("X-RateLimit-Remaining", "14");
            return response;
        }, vakyamHasab: true);
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"vakyamai/raaga-v1","input":"stream me","voice":"vc_custom","language":"en-IN","response_format":"pcm","stream_format":"sse","sample_rate":16000}
            """, Vakyam);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("9", response.Headers.GetValues("X-Characters-Used").Single());
        Assert.Equal("14", response.Headers.GetValues("X-RateLimit-Remaining").Single());
        Assert.Contains("AQIDBA==", wire);
        Assert.Contains("speech.audio.done", wire);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("vc_custom", (string?)sent["voice"]);
        Assert.Equal("pcm", (string?)sent["output_format"]);
        Assert.Equal(16000, (int?)sent["sample_rate"]);
        Assert.Null(sent["stream_format"]);
    }

    [Fact]
    public async Task Vakyam_can_return_the_binary_http_stream_without_sse_framing()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path == "/v1/tts/stream"
            ? Audio("application/octet-stream") : throw new InvalidOperationException(request.Path), vakyamHasab: true);
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"vakyamai/raaga-v1/ta-IN/Archana","input":"test","response_format":"mulaw","stream_format":"audio"}
            """, Vakyam);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/basic", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("wss://api.hasab.ai/ws/stream?ticket=temp-ticket", true)]
    [InlineData("wss://api.hasab.ai.example/ws/stream?ticket=temp-ticket", false)]
    [InlineData("wss://api.hasab.ai/ws/stream?ticket=wrong", false)]
    [InlineData("wss://api.hasab.ai/ws/stream?ticket=temp-ticket&other=1", false)]
    public async Task Hasab_brokers_only_the_validated_ephemeral_credential(string url, bool accepted)
    {
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Json(new JsonObject
        {
            ["websocket_url"] = url, ["ticket"] = "temp-ticket", ["request_id"] = "internal", ["user_id"] = 42
        }.ToJsonString()), vakyamHasab: true);
        using var response = await host.PostAsync("/api/realtime/token/hasabai/tts/amh/Selam", """
            {"sessionConfig":{"providerOptions":{"hasabai":{"text":"speak","sample_rate":8000,"speaker_name":"ignored"}}}}
            """, Hasab);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadGateway, response.StatusCode);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/tts/stream", sent.Path);
        Assert.Equal("speak", (string?)sent.Body!["text"]);
        Assert.Equal("Selam", (string?)sent.Body["speaker_name"]);
        Assert.Equal("amh", (string?)sent.Body["language"]);
        if (!accepted)
        {
            Assert.DoesNotContain("temp-ticket", await response.Content.ReadAsStringAsync());
            return;
        }
        Assert.True(response.Headers.CacheControl?.NoStore);
        var lease = await Read(response);
        Assert.Equal("wss://api.hasab.ai/ws/stream", (string?)lease["url"]);
        Assert.Equal("temp-ticket", (string?)lease["token"]);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange((long)lease["expiresAt"]!, now + 1, now + 60);
        Assert.Null(lease["user_id"]);
    }

    [Theory]
    [InlineData("audio")]
    [InlineData("file")]
    public async Task Hasab_transcription_preserves_native_status_and_rich_upload_metadata(string fileField)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/api/v1/upload-audio", request.Path);
            Assert.Equal("Bearer hasab-fixture-key", request.Headers["Authorization"]);
            return FixtureHost.Json(Transcript, HttpStatusCode.Created);
        }, vakyamHasab: true);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3, 4]), fileField, "meeting.mp3");
        form.Add(new StringContent("hasabai/stt/eng"), "model");
        form.Add(new StringContent("amh"), "language");
        form.Add(new StringContent("1"), "translate");
        form.Add(new StringContent("true"), "timestamp");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Hasab);
        Assert.Equal(HttpStatusCode.Created, native.StatusCode);
        var raw = await Read(native);
        Assert.Equal("Speaker 1", (string?)raw["timestamp"]![0]!["speaker"]);
        var upload = Assert.Single(host.Requests).RawBody!;
        Assert.Matches("name=\"?audio\"?; filename=\"?meeting.mp3", upload);
        Assert.Matches("name=\"?source_language\"?\\r\\n\\r\\neng", upload);
        Assert.Matches("name=\"?language\"?\\r\\n\\r\\namh", upload);
        Assert.Matches("name=\"?translate\"?\\r\\n\\r\\n1", upload);

        using var compatible = await host.PostAsync("/api/transcriptions", """
            {"model":"hasabai/stt","audio":"AQIDBA==","mediaType":"audio/mpeg","providerOptions":{"hasabai":{"source_language":"eng","language":"amh","translate":true,"summarize":true,"diarize":true,"timestamp":true}}}
            """, Hasab);
        var result = await Read(compatible);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal("hello", (string?)result["segments"]![0]!["text"]);
        Assert.Equal(2.5, (double?)result["durationInSeconds"]);
        Assert.Contains("Speaker 1", result["providerMetadata"]!["hasabai"]!.ToJsonString());
        Assert.Contains("tokens_charged", result["providerMetadata"]!["hasabai"]!.ToJsonString());
    }

    [Theory]
    [InlineData("vakyamai/raaga-v1/ta-IN/Archana", "audio/mpeg")]
    [InlineData("hasabai/tts/amh/Selam", "audio/wav")]
    public async Task Media_chat_uses_speech_inference_not_provider_chat(string model, string mime)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/tts/generate" => FixtureHost.Json("""{"audio":"AQIDBA==","format":"mp3","characters_used":5}"""),
            "/api/v1/tts/synthesize" => Audio("audio/wav"),
            _ => throw new InvalidOperationException(request.Path)
        }, vakyamHasab: true);
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, Vakyam, Hasab);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains(mime, wire);
        Assert.Contains("AQIDBA==", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Vakyam_preserves_upstream_payment_status_without_leaking_keys()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"message":"Insufficient credits"}""", HttpStatusCode.PaymentRequired), vakyamHasab: true);
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"vakyamai/raaga-v1/hi-IN/Priya","input":"hi"}""", Vakyam);
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.DoesNotContain(Vakyam.Item2, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Audio(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new(mime) } }
    };
}
