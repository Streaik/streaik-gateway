using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.PyAI;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class PyAITests
{
    private const string Origin = "https://voice.example.test";
    private const string Socket = "wss://api.pyai.com/v1/omni?format=pcm16&rate=24000";
    private const string Ephemeral = "pyai_live_sess_fixture";
    private const string Token = "/api/realtime/token/pyai/omni";
    private static readonly (string, string) Key = ("x-pyai-key", "pyai-project-fixture-key");
    private static readonly byte[] Audio = [1, 0, 3, 0];

    [Fact]
    public async Task Discovery_keeps_Speak_and_Omni_voices_on_their_own_models()
    {
        await using var host = await Start(request => request.Path == "/v1/voices" ? FixtureHost.Json("""
            {"object":"list","data":[{"voice_id":"speak_only","name":"Speak Voice","available_on":["speak"],"synthesis_modes":["streaming","async"],"speak_emotions":["neutral"]},
            {"voice_id":"omni_only","name":"Omni Voice","available_on":["omni"]},{"voice_id":"shared_voice","name":"Both","available_on":["speak","omni"]},
            {"voice_id":"unknown","name":"No advertised surface"}]}
            """) : throw new InvalidOperationException(request.Path));
        using var response = await host.GetAsync("/v1/models", Key);
        var wire = await Success(response);
        Assert.Contains("pyai/pyai-speak/speak_only", wire);
        Assert.DoesNotContain("pyai/omni/speak_only", wire);
        Assert.Contains("pyai/omni/omni_only", wire);
        Assert.DoesNotContain("pyai/pyai-speak/omni_only", wire);
        Assert.Contains("pyai/pyai-speak/shared_voice", wire);
        Assert.Contains("pyai/omni/shared_voice", wire);
        Assert.DoesNotContain("pyai/omni/unknown", wire);
        Assert.Contains("pyai/pyai-hear", wire);
        Assert.DoesNotContain("pyai/pyai-hear/", wire);
    }

    [Fact]
    public async Task HTTP_speech_and_transcription_preserve_native_fields_and_results()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.pyai.com", request.Host);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Key.Item1));
            if (request.Path == "/v1/audio/speech")
            {
                Assert.Equal("pyai-speak", (string?)request.Body?["model"]);
                Assert.Equal("stock_fixture", (string?)request.Body?["voice"]);
                Assert.Equal("happy", (string?)request.Body?["emotion"]);
                Assert.Equal(false, (bool?)request.Body?["stream"]);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Audio) { Headers = { ContentType = new MediaTypeHeaderValue("audio/pcm") } } };
            }
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("pyai-hear", request.RawBody);
            Assert.DoesNotContain("name=language", request.RawBody);
            Assert.Contains("name=smart_format", request.RawBody);
            return FixtureHost.Json("""{"text":"Hello.","duration":1.25,"segments":[{"text":"Hello.","start":0,"end":1.25}],"words":[{"word":"Hello.","start":0,"end":1.25}]}""");
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"pyai/pyai-speak/stock_fixture","input":"Hello","response_format":"pcm","emotion":"happy","sample_rate":16000,"stream":false}
            """, Key);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("audio/pcm", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Audio, await speech.Content.ReadAsByteArrayAsync());

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Audio) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav");
        form.Add(new StringContent("pyai/pyai-hear"), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("true"), "smart_format");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        Assert.Contains("words", await Success(native));
        using var batch = await host.PostAsync("/api/transcriptions", """
            {"model":"pyai/pyai-hear","audio":"AQADAA==","mediaType":"audio/wav","providerOptions":{"pyai":{"smart_format":true}}}
            """, Key);
        var wire = await Success(batch);
        Assert.Contains("Hello.", wire);
        Assert.Contains("words", wire);
        Assert.DoesNotContain(Key.Item2, wire);
    }

    [Theory]
    [InlineData("valid", HttpStatusCode.OK)]
    [InlineData("expired", HttpStatusCode.BadGateway)]
    [InlineData("unsafe-url", HttpStatusCode.BadGateway)]
    [InlineData("key", HttpStatusCode.BadGateway)]
    [InlineData("budget", HttpStatusCode.Forbidden)]
    public async Task Omni_mints_only_browser_bound_ephemeral_credentials(string scenario, HttpStatusCode expected)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.pyai.com", request.Host);
            Assert.Equal("/v1/omni/sessions", request.Path);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("Origin"));
            Assert.Equal(Origin, (string?)request.Body?["allowed_origins"]?[0]);
            Assert.Single(request.Body!["allowed_origins"]!.AsArray());
            Assert.Equal(60, (int?)request.Body?["ttl_seconds"]);
            Assert.DoesNotContain(Key.Item2, request.RawBody);
            if (scenario == "budget") return FixtureHost.Json("""{"error":{"code":"key_budget_delegation_unsupported","message":"pyai-project-fixture-key"}}""", HttpStatusCode.Forbidden);
            return FixtureHost.Json(new JsonObject
            {
                ["token"] = scenario == "key" ? Key.Item2 : Ephemeral,
                ["url"] = scenario == "unsafe-url" ? Socket + "&api_key=" + Key.Item2 : Socket,
                ["expires_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (scenario == "expired" ? -1000 : 55000)
            }.ToJsonString());
        });
        using var missing = await host.PostAsync(Token, "{}", Key);
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        using var foreign = await host.PostAsync(Token, "{}", Key, ("Origin", Origin + ".attacker.test"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var hear = await host.PostAsync("/api/realtime/token/pyai/pyai-hear", "{}", Key, ("Origin", Origin));
        Assert.Equal(HttpStatusCode.Forbidden, hear.StatusCode);
        Assert.Empty(host.Requests);

        using var response = await host.PostAsync(Token, "{}", Key, ("Origin", Origin));
        Assert.Equal(expected, response.StatusCode);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key.Item2, wire);
        if (response.IsSuccessStatusCode)
        {
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = JsonNode.Parse(wire)!;
            Assert.Equal(Ephemeral, (string?)body["token"]);
            Assert.Equal(Socket, (string?)body["url"]);
            Assert.InRange((long)body["expiresAt"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        }
        else Assert.DoesNotContain(Ephemeral, wire);
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddPyAI(), additionalHttpClients: ["pyai"],
            configureHost: builder => builder.Configuration["Realtime:BrowserOrigins:0"] = Origin);
}
