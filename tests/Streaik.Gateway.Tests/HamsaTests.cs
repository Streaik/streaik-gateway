using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class HamsaTests
{
    private const string Agent = "cce90897-5108-45bf-b849-693f0ec352b3";
    private const string Other = "3f9d1c2e-7b0a-4f7e-9a51-2c64d0b8e1aa";
    private const string Voice = "bf1f8b18-bb5d-40b6-a46b-89274ea800a2";
    private const string Wav = "UklGRiQAAABXQVZFZm10IBAAAAABAAEAgD4AAAB9AAACABAAZGF0YQAAAAA=";
    private const string Token = "/api/realtime/token/hamsa/agents/" + Agent;
    private const string Speech = "hamsa/tts/default/" + Voice;
    private static readonly (string Name, string Value) Key = ("X-Hamsa-Key", "sk_fixture_project");
    private static readonly (string Name, string Value) OtherKey = ("X-Hamsa-Key", "sk_other_project");

    [Fact]
    public async Task Discovery_uses_the_caller_key_and_paginates_without_guessing_call_eligibility()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v2/tts/voices/catalog" when request.Headers["Authorization"] == $"Token {OtherKey.Value}" => FixtureHost.Json("{}", HttpStatusCode.Forbidden),
            "/v2/tts/voices/catalog" => FixtureHost.Json($$"""{"voices":[{"id":"{{Voice}}","name":"Amanda","language":"en-US","gender":"female"}]}"""),
            "/v2/voice-agents?skip=1&take=30" when request.Headers["Authorization"] == $"Token {OtherKey.Value}" =>
                Agents(1, new { id = Other, name = "Other Project" }),
            "/v2/voice-agents?skip=1&take=30" => Agents(31, new { id = Agent, name = "Customer Support", type = "Flow Agent", webhookAuth = Key.Value }),
            "/v2/voice-agents?skip=2&take=30" => Agents(31, new { id = Other, name = "Transcriber", type = "Transcription Agent" }, new { id = Agent, name = "Duplicate" }),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("hamsa/", await GatewayTests.Success(unkeyed));
        Assert.Empty(host.Requests);
        using var first = await host.GetAsync("/v1/models", Key);
        var wire = await GatewayTests.Success(first);
        Assert.DoesNotContain(Key.Value, wire);
        var models = JsonNode.Parse(wire)!["data"]!.AsArray();
        var speech = Assert.Single(models, model => (string?)model!["id"] == Speech);
        Assert.Equal("voice", (string?)Assert.Single(speech!["tags"]!.AsArray()));
        Assert.Contains(models, model => (string?)model!["id"] == "hamsa/stt/s4" && (string?)model["type"] == "transcription");
        var agents = models.Where(model => ((string?)model!["id"])?.StartsWith("hamsa/agents/") == true).ToArray();
        Assert.Equal(new[] { "Customer Support", "Transcriber" }, agents.Select(model => (string?)model!["name"]).Order());
        Assert.All(agents, model =>
        {
            Assert.Equal("audio", (string?)model!["type"]);
            Assert.Equal("realtime", (string?)Assert.Single(model["tags"]!.AsArray()));
        });
        Assert.All(host.Requests, request => Assert.Equal($"Token {Key.Value}", request.Headers["Authorization"]));

        using var second = await host.GetAsync("/v1/models", OtherKey);
        var other = await GatewayTests.Success(second);
        Assert.DoesNotContain(Agent, other);
        Assert.DoesNotContain(Voice, other);
        Assert.Contains("Other Project", other);
        Assert.Equal(5, host.Requests.Count);
    }

    [Fact]
    public async Task Speech_preserves_native_style_and_streams_wav_on_existing_routes()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v3/realtime/connector/tts-stream", request.Path);
            Assert.Equal($"Token {Key.Value}", request.Headers["Authorization"]);
            Assert.Equal("Hello", (string?)request.Body!["text"]);
            Assert.Equal(Voice, (string?)request.Body["voiceId"]);
            Assert.Equal("default", (string?)request.Body["model"]);
            Assert.Equal("calm", (string?)request.Body["emotion"]);
            Assert.Equal(false, (bool?)request.Body["autoEmotion"]);
            Assert.Equal("16k", (string?)request.Body["sampleRate"]);
            Assert.Equal("reply-1", (string?)request.Body["generationId"]);
            Assert.Null(request.Body["projectId"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert.FromBase64String(Wav)) { Headers = { ContentType = new("audio/wav") } } };
        });
        const string Options = """{"hamsa":{"model":"wrong","voiceId":"wrong","emotion":"calm","autoEmotion":false,"sampleRate":"16k","generationId":"reply-1","projectId":"ignored"}}""";
        using var speech = await host.PostAsync("/api/speech", $$$"""{"model":"{{{Speech}}}","text":"Hello","providerOptions":{{{Options}}}}""", Key);
        var result = JsonNode.Parse(await GatewayTests.Success(speech))!;
        Assert.Equal(Wav, (string?)result["audio"]!["base64"]);
        Assert.Equal(16000, (int?)result["providerMetadata"]!["hamsa"]!["sampleRate"]);
        using var native = await host.PostAsync("/v1/audio/speech", $$$"""{"model":"{{{Speech}}}","input":"Hello","stream_format":"sse","providerOptions":{{{Options}}}}""", Key);
        Assert.Contains("speech.audio.done", await GatewayTests.Success(native));
        using var streamed = await host.PostAsync("/api/speech/stream", $$$"""{"model":"{{{Speech}}}","text":[{"text":"Hello"}],"providerOptions":{{{Options}}}}""", Key);
        Assert.Contains(Wav, await GatewayTests.Success(streamed));
        using var chat = await host.PostAsync("/api/chat", $$$"""{"model":"{{{Speech}}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],"providerMetadata":{{{Options}}}}""", Key);
        Assert.Contains("synthesize_speech", await GatewayTests.Success(chat));
    }

    [Fact]
    public async Task Transcription_posts_wav_as_base64_and_preserves_the_native_envelope()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/realtime/stt", request.Path);
            Assert.Equal(Wav, (string?)request.Body!["audioBase64"]);
            Assert.Equal("s4", (string?)request.Body["model"]);
            Assert.Equal("en", (string?)request.Body["language"]);
            Assert.Equal(true, (bool?)request.Body["isEosEnabled"]);
            Assert.Equal(.35, (double?)request.Body["eosThreshold"]);
            Assert.Null(request.Body["projectId"]);
            return FixtureHost.Json("""{"success":true,"message":"ok","data":{"text":"hello","future":[null,7]}}""");
        });
        using var sdk = await host.PostAsync("/api/transcriptions", $$$$"""{"model":"hamsa/stt/s4","audio":"{{{{Wav}}}}","mediaType":"audio/wav","providerOptions":{"hamsa":{"language":"en","isEosEnabled":true,"eosThreshold":0.35,"audioBase64":"wrong","projectId":"ignored"}}}""", Key);
        var body = JsonNode.Parse(await GatewayTests.Success(sdk))!;
        Assert.Equal("hello", (string?)body["text"]);
        Assert.Equal(7, (int?)body["providerMetadata"]!["hamsa"]!["data"]!["future"]![1]);

        using var form = new MultipartFormDataContent
        {
            { new StringContent("hamsa/stt/s4"), "model" }, { new StringContent("en"), "language" },
            { new StringContent("true"), "isEosEnabled" }, { new StringContent("0.35"), "eosThreshold" },
            { new ByteArrayContent(Convert.FromBase64String(Wav)) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav" }
        };
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        Assert.Equal("hello", (string?)JsonNode.Parse(await GatewayTests.Success(native))!["text"]);
        using var unsupported = await host.PostAsync("/api/transcriptions", """{"model":"hamsa/stt/s4","audio":"AQID","mediaType":"audio/wav"}""", Key);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, unsupported.StatusCode);
        using var streaming = new MultipartFormDataContent
        {
            { new StringContent("hamsa/stt/s4"), "model" }, { new StringContent("true"), "stream" },
            { new ByteArrayContent(Convert.FromBase64String(Wav)), "file", "clip.wav" }
        };
        using var rejected = await host.PostFormAsync("/v1/audio/transcriptions", streaming, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Broker_mints_fresh_agent_bound_tokens_and_returns_only_the_join_credential()
    {
        var expiry = DateTimeOffset.UtcNow.AddSeconds(30);
        var calls = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/voice-agents/call-token", request.Path);
            Assert.Equal($"Token {Key.Value}", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("Origin"));
            Assert.Equal(Agent, (string?)request.Body!["voiceAgentId"]);
            Assert.Equal("visitor", (string?)request.Body["callerKey"]);
            return FixtureHost.Json(JsonSerializer.Serialize(new { success = true, data = new {
                callToken = $"ct_fixture_{++calls}", expiresAt = expiry, resolved = new { privateField = Key.Value }
            } }), HttpStatusCode.Created);
        });
        using var bad = await host.PostAsync(Token, """{"sessionConfig":{"providerOptions":{"hamsa":{"voiceAgentId":"other"}}}}""", Key);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var publicKey = await host.PostAsync(Token, "{}", (Key.Name, "pk_fixture"));
        Assert.Equal(HttpStatusCode.Forbidden, publicKey.StatusCode);
        for (var i = 1; i <= 2; i++)
        {
            using var response = await host.PostAsync(Token, """{"sessionConfig":{"providerOptions":{"hamsa":{"callerKey":"visitor"}}}}""", Key, ("Origin", "https://web.example"));
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            var json = JsonNode.Parse(await GatewayTests.Success(response))!.AsObject();
            Assert.Equal(3, json.Count);
            Assert.Equal($"ct_fixture_{i}", (string?)json["token"]);
            Assert.Equal(expiry.ToUnixTimeSeconds(), (long?)json["expiresAt"]);
            Assert.Equal("https://api.tryhamsa.com", (string?)json["url"]);
        }
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Broker_does_not_expose_an_expired_token()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"success":true,"data":{"callToken":"ct_fixture_expired","expiresAt":"2000-01-01T00:00:30.000Z"}}""", HttpStatusCode.Created));
        using var response = await host.PostAsync(Token, "{}", Key);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("ct_fixture_expired", await response.Content.ReadAsStringAsync());
    }

    private static HttpResponseMessage Agents(int total, params object[] voiceAgents)
        => FixtureHost.Json(JsonSerializer.Serialize(new { success = true, data = new { total, filtered = voiceAgents.Length, voiceAgents } }));

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.tryhamsa.com", request.Host);
            return respond(request);
        }, configureHost: builder => builder.Services.AddHamsa(), additionalHttpClients: ["hamsa"]);
}
