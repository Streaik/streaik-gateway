using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class WhissleTests
{
    private static readonly (string, string) Key = ("x-whissle-key", "wsk_fixture_workspace_key");
    private const string Transcript = """
        {"text":"Hello","duration_seconds":12.4,"diarized":true,"cost_usd":"0.00124", "warnings":["fixture warning"],
         "segments":[{"text":"Hello","speaker":0,"start":0,"end":3.2}],"metadata":{"emotion":"EMOTION_NEUTRAL"}}
        """;

    [Fact]
    public async Task Discovery_uses_the_model_voice_catalog_and_only_lists_embed_enabled_agents_for_the_key()
    {
        var first = Guid.NewGuid();
        var disabled = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/bot/api/models/voices" => FixtureHost.Json("""{"voices":[{"id":"vendor/custom voice","name":"Harbor"},{"id":"vendor/custom voice"}]}"""),
            "/bot/api/agents" when request.Headers["Authorization"] == "Bearer " + Key.Item2 => FixtureHost.Json($$"""
                [{"id":"{{first:D}}","name":"Support","system_prompt":"private"},{"id":"{{disabled:D}}","name":"Disabled"}]
                """),
            "/bot/api/agents" => FixtureHost.Json($$"""[{"id":"{{other:D}}","name":"Other"}]"""),
            var path when path == $"/bot/api/agents/{disabled:D}/embed" => FixtureHost.Json("""{"embed_enabled":false}"""),
            var path when path == $"/bot/api/agents/{other:D}/embed" || path == $"/bot/api/agents/{first:D}/embed" =>
                FixtureHost.Json("""{"embed_enabled":true,"embed_key":"never publish"}"""),
            "/bot/api/models/tts" => Mp3(),
            _ => throw new InvalidOperationException(request.Path)
        }, whissle: true);

        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("whissle/", await GatewayTests.Success(unkeyed));
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Key);
        var wire = await GatewayTests.Success(keyed);
        var models = JsonNode.Parse(wire)!["data"]!.AsArray();
        var agent = Assert.Single(models, model => (string?)model?["type"] == "audio");
        Assert.Equal($"whissle/agents/{first:D}", (string?)agent!["id"]);
        Assert.Contains(agent["tags"]!.AsArray(), tag => (string?)tag == "realtime");
        Assert.DoesNotContain("private", wire);
        Assert.DoesNotContain("never publish", wire);
        var voice = Assert.Single(models, model => (string?)model?["name"] == "Harbor");
        var voiceModel = (string)voice!["id"]!;
        Assert.StartsWith("whissle/tts/", voiceModel);
        Assert.DoesNotContain('/', voiceModel["whissle/tts/".Length..]);
        Assert.All(host.Requests, request => Assert.Equal("GET", request.Method));

        using var second = await host.GetAsync("/v1/models", (Key.Item1, "wsk_other_fixture"));
        var secondWire = await GatewayTests.Success(second);
        Assert.Contains($"whissle/agents/{other:D}", secondWire);
        Assert.DoesNotContain($"whissle/agents/{first:D}", secondWire);
        using var speech = await host.PostAsync("/api/speech", new JsonObject { ["model"] = voiceModel, ["text"] = "Hello", ["voice"] = "other" }.ToJsonString(), Key);
        Assert.Equal("vendor/custom voice", (string?)host.Requests.Last().Body!["voice"]);
        Assert.Equal("mp3", (string?)(await Read(speech))["audio"]!["format"]);
    }

    [Fact]
    public async Task Speech_preserves_mp3_billing_and_existing_chat_route()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/bot/api/models/tts", request.Path);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("x-whissle-key"));
            return Mp3();
        }, whissle: true);
        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"whissle/tts","input":"Hello"}""", Key);
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal("audio/mpeg", native.Content.Headers.ContentType?.MediaType);
        Assert.Equal("0.00015", Assert.Single(native.Headers.GetValues("X-Cost-USD")));
        Assert.Equal("5", Assert.Single(native.Headers.GetValues("X-Characters")));
        Assert.False(native.Headers.Contains("Set-Cookie"));
        Assert.Equal("Hello", (string?)host.Requests.Last().Body!["text"]);
        Assert.False(host.Requests.Last().Body!.AsObject().ContainsKey("voice"));

        using var compat = await host.PostAsync("/api/chat", """
            {"model":"whissle/tts/fixture","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, Key);
        Assert.Contains("audio/mpeg", await GatewayTests.Success(compat));
        Assert.Equal("fixture", (string?)host.Requests.Last().Body!["voice"]);
    }

    [Fact]
    public async Task Batch_transcription_preserves_wire_metadata_and_refuses_realtime()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/bot/api/models/transcribe", request.Path);
            Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]);
            Assert.StartsWith("multipart/form-data;", request.ContentType);
            Assert.Contains("name=file", request.RawBody);
            return FixtureHost.Json(Transcript);
        }, whissle: true);

        using var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "test.wav");
        form.Add(new StringContent("whissle/stt/en-in-tech-misc"), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        var raw = await Read(native);
        Assert.Equal(12.4, (double?)raw["duration"]);
        Assert.Equal(0, (int?)raw["segments"]![0]!["speaker"]);
        Assert.Contains("en-in-tech-misc", host.Requests.Last().RawBody);
        Assert.DoesNotContain("response_format", host.Requests.Last().RawBody);

        using var compat = await host.PostAsync("/api/transcriptions", """
            {"model":"whissle/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"whissle":{"language":"en","diarize":true}}}
            """, Key);
        var result = await Read(compat);
        Assert.Equal("Hello", (string?)result["text"]);
        Assert.Equal(12.4, (double?)result["durationInSeconds"]);
        Assert.Equal("fixture warning", (string?)result["warnings"]![0]);
        Assert.Equal("EMOTION_NEUTRAL", (string?)result["providerMetadata"]!["whissle"]!["metadata"]!["emotion"]);
        Assert.Contains("name=diarize", host.Requests.Last().RawBody);
        Assert.Contains("name=language", host.Requests.Last().RawBody);
        using var realtime = await host.PostAsync("/api/realtime/token/whissle/stt", "{}", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, realtime.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("temporary.voice.token", 60, true)]
    [InlineData("wsk_fixture_workspace_key", 60, false)]
    [InlineData("wpk_long_lived", 60, false)]
    [InlineData("temporary.voice.token", 0, false)]
    public async Task Session_mint_binds_the_agent_and_only_returns_the_ephemeral_credential(string token, int ttl, bool succeeds)
    {
        var id = Guid.NewGuid();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/bot/api/embed/session-token", request.Path);
            Assert.Equal($"{id:D}", (string?)request.Body!["agent_id"]);
            Assert.Equal(Key.Item2, (string?)request.Body["api_key"]);
            Assert.Equal(2, request.Body.AsObject().Count);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json(new JsonObject { ["token"] = token, ["expires_in"] = ttl, ["transport"] = new JsonObject { ["kind"] = "livekit", ["token"] = "private" } }.ToJsonString());
        }, whissle: true);
        using var response = await host.PostAsync("/v1/realtime/client_secrets", $$$$"""
            {"session":{"model":"whissle/agents/{{{{id:D}}}}"},"providerOptions":{"whissle":{"agent_id":"wrong","transport":"livekit"}}}
            """, Key);
        Assert.Equal(succeeds ? HttpStatusCode.OK : HttpStatusCode.BadGateway, response.StatusCode);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Key.Item2, wire);
        Assert.DoesNotContain("private", wire);
        if (!succeeds) return;
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal(token, (string?)body["value"]);
        Assert.Equal("https://aws-gateway-backend.whissle.ai/bot", (string?)body["url"]);
        Assert.InRange((long)body["expires_at"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 55, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Mp3()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("ID3fixture"u8.ToArray()) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        response.Headers.Add("X-Cost-USD", "0.00015");
        response.Headers.Add("X-Characters", "5");
        response.Headers.Add("Set-Cookie", "private=fixture");
        return response;
    }
}
