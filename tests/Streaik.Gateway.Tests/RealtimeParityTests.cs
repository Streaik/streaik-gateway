using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class RealtimeParityTests
{
    private const string ClientSecrets = "/v1/realtime/client_secrets";
    private const string LiveSessions = "/v1/live/sessions";
    private const string FixtureKey = "server-credential-fixture";

    [Fact]
    public async Task Browser_realtime_models_are_listed_with_canonical_tag_and_media_type()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path.Split('?', 2)[0] switch
        {
            "/v3/languages" => FixtureHost.Json("""[{"lang":"NL","name":"Dutch","usable_as_target":true}]"""),
            "/v3/audio/models" => FixtureHost.Json("""{"models":[{"id":"vendor/realtime","output_modalities":["audio"]},{"id":"vendor/realtime-stt","output_modalities":["text"]}]}"""),
            "/v1/agent/agents" => FixtureHost.Json("""{"agents":[{"agent_id":"demo","status":"active","publication_state":"live"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, avianFishAudioLumaAI: true, configure: services => services.AddDeepL().AddOpperAI().AddPalabraAI(),
            additionalHttpClients: ["deepl", "opperai", "palabraai"]);
        using var response = await host.GetAsync("/v1/models", Key("deepl"), Key("opperai"), Key("fishaudio"), Key("palabraai"));
        var models = (await Success(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!, row => row!);
        foreach (var (id, type) in new (string, string)[] { ("deepl/voice-realtime", "transcription"),
            ("deepl/voice-realtime/translate-to/NL", "transcription"), ("opperai/vendor/realtime", "audio"),
            ("opperai/vendor/realtime-stt", "transcription"), ("fishaudio/agents/demo", "audio"), ("palabraai/stt", "transcription"),
            ("palabraai/tts", "speech"), ("palabraai/s2s", "audio") })
        {
            Assert.True(models.TryGetValue(id, out var item), $"Missing model {id}");
            Assert.Equal(type, (string?)item["type"]);
            var tags = item["tags"]!.AsArray().Select(tag => (string?)tag).ToArray();
            Assert.Single(tags, tag => tag == "realtime");
            Assert.DoesNotContain("real-time", tags);
        }
    }

    [Theory]
    [InlineData("deepl/voice-realtime/translate-to/nl", "api.deepl.com", "/v3/voice/realtime", "Authorization", "DeepL-Auth-Key ", """{"future":[null,true],"target_languages":["xx"]}""", """{"token":"ticket","streaming_url":"wss://voice.deepl.com/live?route=1","future":{"version":2}}""")]
    [InlineData("niavoice/nia-realtime-1", "niavoices.com", "/v1/realtime/session", "Authorization", "Bearer ", """{"future":[null,true]}""", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("niavoice/nia-conversational-en", "niavoices.com", "/v1/realtime/conversational", "Authorization", "Bearer ", "{}", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("niavoice/nia-realtime-tts-1", "niavoices.com", "/v1/realtime/tts", "Authorization", "Bearer ", "{}", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("niavoice/nia-realtime-stt-1", "niavoices.com", "/v1/realtime/stt", "Authorization", "Bearer ", "{}", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("niavoice/nia-live-stt-auto-1", "niavoices.com", "/v1/realtime/stt/auto", "Authorization", "Bearer ", "{}", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("niavoice/nia-live-stt-lang-1", "niavoices.com", "/v1/realtime/stt/lang", "Authorization", "Bearer ", "{}", """{"token":"ticket","expires_in":60,"future":{"version":2}}""")]
    [InlineData("speakai/live-transcription", "api.speakai.co", "/v1/live-transcription/token", "x-speakai-key", "", """{"future":[null,true]}""", """{"data":{"jwt":"ticket","ttl":60},"future":{"version":2}}""")]
    [InlineData("agentphone/agent-1", "api.agentphone.ai", "/v1/calls/web", "Authorization", "Bearer ", """{"agentId":"other"}""", """{"accessToken":"ticket","future":{"version":2}}""")]
    [InlineData("opperai/vendor/model", "api.opper.ai", "/v3/realtime-sessions", "Authorization", "Bearer ", """{"ttl_seconds":40,"config":{"future":[null,true]}}""", """{"client_secret":"ticket","expires_at":"2090-01-01T00:00:00Z","ws_url":"wss://voice.opper.ai/live","future":{"version":2}}""")]
    [InlineData("palabraai/s2s", "api.palabra.ai", "/session-storage/v2/sessions", "Authorization", "Bearer ", """{"connection_type":"webrtc","future":[null,true]}""", """{"data":{"token":"ticket","intent":"s2s","connection_type":"webrtc","future":{"version":2}}}""")]
    [InlineData("palabraai/stt", "api.palabra.ai", "/session-storage/v2/sessions", "Authorization", "Bearer ", "{}", """{"data":{"token":"ticket","future":{"version":2}}}""")]
    [InlineData("palabraai/tts", "api.palabra.ai", "/session-storage/v2/sessions", "Authorization", "Bearer ", "{}", """{"data":{"token":"ticket","future":{"version":2}}}""")]
    [InlineData("xpectrum/agent-1", "cloud.xpectrum.dev", "/v1/voice/tokens/generate", "x-api-key", "", """{"future":[null,true]}""", """{"token":"ticket","expires_in":"60","livekit_url":"https://voice.livekit.cloud","future":{"version":2}}""")]
    public async Task Client_secrets_preserve_native_connection_data(string model, string hostName, string upstreamPath,
        string authHeader, string authPrefix, string options, string response)
    {
        var id = model.Split('/')[0];
        await using var host = await Start(_ => FixtureHost.Json(response));
        var request = new JsonObject { ["model"] = model, ["providerOptions"] = new JsonObject { [id] = JsonNode.Parse(options), ["other"] = new JsonObject { ["notForwarded"] = true } } };
        using var result = await host.PostAsync(ClientSecrets, request.ToJsonString(), Key(id), Key("openai"));
        var body = await Success(result);
        Assert.True(result.Headers.CacheControl?.NoStore);
        Assert.Equal("ticket", (string?)body["value"]);
        Assert.True((long?)body["expires_at"] > 0);
        var meta = body["providerMetadata"]![id]!;
        Assert.Equal(2, (int?)(id == "opperai" ? meta["response"] : meta)!["future"]!["version"]);
        Assert.DoesNotContain(FixtureKey, body.ToJsonString());
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("POST", upstream.Method);
        Assert.Equal(hostName, upstream.Host);
        Assert.Equal(upstreamPath, upstream.Path);
        Assert.Equal(authPrefix + FixtureKey, upstream.Headers[authHeader]);
        Assert.DoesNotContain("notForwarded", upstream.RawBody!);
        Assert.DoesNotContain("X-OpenAI-Key", upstream.Headers.Keys);
        if (id == "xpectrum") Assert.Equal("Bearer " + FixtureKey, upstream.Headers["Authorization"]);
        if (id == "deepl")
        {
            Assert.Equal("nl", (string?)upstream.Body!["target_languages"]![0]);
            Assert.Equal("audio/pcm;encoding=s16le;rate=16000", (string?)upstream.Body["source_media_content_type"]);
            Assert.Equal("wss://voice.deepl.com/live?route=1", (string?)body["url"]);
        }
        if (id == "agentphone") Assert.Equal("agent-1", (string?)upstream.Body!["agentId"]);
        if (id == "opperai") Assert.Equal("vendor/model", (string?)upstream.Body!["config"]!["model"]);
        if (id == "speakai") Assert.Equal("socket.io", (string?)meta["connection"]!["protocol"]);
        if (options.Contains("future", StringComparison.Ordinal))
            Assert.True((bool?)(id == "opperai" ? upstream.Body!["config"] : upstream.Body)!["future"]![1]);
    }

    [Fact]
    public async Task Typed_token_keeps_provider_options_as_input_and_does_not_expand_the_response()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"token":"ticket","expires_in":60,"livekit_url":"wss://room.livekit.cloud","extra":true}"""));
        using var result = await host.PostAsync("/api/realtime/token/xpectrum/app-1", """
            {"sessionConfig":{"providerOptions":{"xpectrum":{"opaque":{"keep":null}}}}}
            """, Key("xpectrum"));
        var body = await Success(result);
        Assert.Equal("ticket", (string?)body["token"]);
        Assert.Equal("wss://room.livekit.cloud", (string?)body["url"]);
        Assert.False(body.ContainsKey("providerMetadata"));
        var upstream = Assert.Single(host.Requests);
        Assert.True(((JsonObject)upstream.Body!["opaque"]!).ContainsKey("keep"));
        using var unsupported = await host.PostAsync("/api/realtime/token/xpectrum/app-1", """{"sessionConfig":{"voice":"voice"}}""", Key("xpectrum"));
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Inworld_signs_token_requests_and_negotiates_sdp_separately()
    {
        const string secret = "signing-secret-fixture";
        var credentials = ("X-Inworld-Key", Convert.ToBase64String(Encoding.UTF8.GetBytes("app-id:" + secret)));
        await using var host = await Start(req => req.Path.EndsWith("token:generate", StringComparison.Ordinal)
            ? FixtureHost.Json("""{"token":"short-lived","type":"Bearer","expirationTime":"2090-01-01T00:00:00Z"}""")
            : FixtureHost.Json("""{"id":"rtc_1","sdp":"v=0\r\nanswer"}"""));
        using var token = await host.PostAsync(ClientSecrets, """{"session":{"model":"inworld/openai/gpt-4o"}}""", credentials);
        Assert.Equal("https://api.inworld.ai/v1/realtime/ice-servers", (string?)(await Success(token))["providerMetadata"]!["inworld"]!["iceServersUrl"]);
        var signed = Assert.Single(host.Requests);
        Assert.Equal("app-id", (string?)signed.Body!["api_key"]);
        const string scheme = "IW1-HMAC-SHA256 ";
        var auth = signed.Headers["Authorization"];
        Assert.StartsWith(scheme, auth);
        var fields = auth[scheme.Length..].Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var hmac = Encoding.UTF8.GetBytes("IW1" + secret);
        foreach (var part in new[] { fields["DateTime"], signed.Host, "ai.inworld.engine.v1.SessionTokens/GenerateSessionToken", fields["Nonce"], "iw1_request" })
            hmac = HMACSHA256.HashData(hmac, Encoding.UTF8.GetBytes(part));
        Assert.Equal(Convert.ToHexStringLower(hmac), fields["Signature"]);
        using var session = await host.PostAsync("/api/realtime/session/inworld/SERVICE_PROVIDER_OPENAI/gpt-4o", """
            {"sdp":"v=0\r\noffer","sessionConfig":{"voice":"engine","turnDetection":null,"providerOptions":{"inworld":{"session":{"audio":{"input":{"transcription":{"prompts":["product"]}}}}}}}}
            """, credentials);
        var body = await Success(session);
        Assert.Equal("rtc_1", (string?)body["sessionId"]);
        Assert.Equal("v=0\r\nanswer", (string?)body["sdp"]);
        var rtc = host.Requests.Last();
        Assert.Equal("/v1/realtime/calls", rtc.Path);
        Assert.Equal("Basic " + credentials.Item2, rtc.Headers["Authorization"]);
        Assert.Equal("openai/gpt-4o", (string?)rtc.Body!["session"]!["model"]);
        var input = (JsonObject)rtc.Body["session"]!["audio"]!["input"]!;
        Assert.True(input.ContainsKey("turn_detection"));
        Assert.Null(input["turn_detection"]);
        Assert.Equal("product", (string?)input["transcription"]!["prompts"]![0]);
    }

    [Theory]
    [InlineData("agent", """{"agentId":"agent-1","channelType":"webrtc","apiVersion":"2026-01","tags":{"keep":null}}""", "/public/agents/agent-1/connections")]
    [InlineData("companion", """{"companionId":"comp-1","providerConfig":{"name":"fixture"},"tags":{"keep":null}}""", "/public/connections")]
    public async Task Napster_uses_client_secret_and_live_transport_extensions(string model, string nativeOptions, string path)
    {
        var details = """{"expiresAt":"2090-01-01T00:00:00Z","connection":{"id":"rtc_1","signalingEndpoint":"wss://rtc.example.com/live","iceServers":[{"urls":["stun:stun.example.com"]}]}}""";
        var ticket = Convert.ToBase64String(Encoding.UTF8.GetBytes(details));
        await using var host = await Start(_ => FixtureHost.Json($$$"""{"token":"{{{ticket}}}","connection":{"id":"conn_1"},"future":[null,1]}"""));
        using var response = await host.PostAsync(ClientSecrets, $$$"""{"model":"napster/{{{model}}}","providerOptions":{"napster":{{{nativeOptions}}}}}""", Key("napster"));
        var secret = await Success(response);
        Assert.Equal(ticket, (string?)secret["value"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(details), secret["providerMetadata"]!["napster"]!["connectionDetails"]));
        var session = (JsonObject)JsonNode.Parse(nativeOptions)!;
        session["model"] = "napster/" + model;
        using var live = await host.PostAsync(LiveSessions, new JsonObject { ["session"] = session, ["transport"] = new JsonObject { ["type"] = "napster" } }.ToJsonString(), Key("napster"));
        Assert.Equal(HttpStatusCode.Created, live.StatusCode);
        Assert.True(live.Headers.CacheControl?.NoStore);
        var body = await Success(live);
        Assert.Equal("conn_1", (string?)body["session"]!["id"]);
        Assert.Equal("napster", (string?)body["transport"]!["type"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(details), body["transport"]!["connectionDetails"]));
        Assert.Equal(1, (int?)body["transport"]!["response"]!["future"]![1]);
        Assert.Equal(2, host.Requests.Count);
        foreach (var call in host.Requests)
        {
            Assert.Equal(path, call.Path);
            Assert.Equal(FixtureKey, call.Headers["X-Api-Key"]);
            Assert.NotNull(call.Body!["tags"]);
            Assert.Null(call.Body["apiVersion"]);
            Assert.Null(call.Body["agentId"]);
            Assert.Null(call.Body["store"]);
            if (model == "agent") Assert.Equal("2026-01", call.Headers["X-API-Version"]);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Server_keys_are_not_returned_or_retried(HttpStatusCode upstreamStatus)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""{"token":"ticket","expires_in":60,"nested":{"serverKey":"{{{FixtureKey}}}"}}""", upstreamStatus));
        using var result = await host.PostAsync(ClientSecrets, """{"model":"niavoice/nia-realtime-1"}""", Key("niavoice"));
        Assert.False(result.IsSuccessStatusCode);
        Assert.DoesNotContain(FixtureKey, await result.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Gpt_live_generic_session_uses_live_and_keeps_the_generic_response()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"session":{"id":"live-session"},"transport":{"type":"webrtc","sdp":"v=0\r\nanswer"}}""", HttpStatusCode.Created));
        using var result = await host.PostAsync("/api/realtime/session/openai/gpt-live-1", """
            {"sdp":"v=0\r\noffer","sessionConfig":{"voice":"alloy","instructions":"be concise","providerOptions":{"openai":{"session":{"future":{"native":true}}}}}}
            """, Key("openai"));
        var body = await Success(result);
        Assert.Equal("live-session", (string?)body["sessionId"]);
        Assert.Equal("v=0\r\nanswer", (string?)body["sdp"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(LiveSessions, upstream.Path);
        Assert.Equal("gpt-live-1", (string?)upstream.Body!["session"]!["model"]);
        Assert.Equal(false, (bool?)upstream.Body["session"]!["store"]);
        Assert.Equal("alloy", (string?)upstream.Body["session"]!["audio"]!["output"]!["voice"]);
        Assert.Equal("v=0\r\noffer", (string?)upstream.Body["transport"]!["sdp"]);
        Assert.True((bool?)upstream.Body["session"]!["future"]!["native"]);
    }

    [Theory]
    [InlineData("gpt-live-1.2-2026-12-18/luciernaga", "gpt-live-1.2-2026-12-18", "\"luciernaga\"")]
    [InlineData("gpt-live-1.2", "gpt-live-1.2", "{\"id\":\"voice_custom\"}")]
    public async Task Gpt_live_resolves_voice_slugs_without_changing_base_custom_voices(string model, string nativeModel, string nativeVoice)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"session":{"id":"live_1"},"transport":{"type":"webrtc","sdp":"answer"}}""", HttpStatusCode.Created));
        using var result = await host.PostAsync(LiveSessions, $$$$"""
            {"session":{"model":"openai/{{{{model}}}}","audio":{"output":{"voice":{"id":"voice_custom"}}},"future":[null,true]},"transport":{"type":"webrtc","sdp":"offer"}}
            """, Key("openai"));
        await Success(result);
        var wire = Assert.Single(host.Requests).Body!["session"]!;
        Assert.Equal(nativeModel, (string?)wire["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(nativeVoice), wire["audio"]!["output"]!["voice"]));
        Assert.True((bool?)wire["future"]![1]);
        Assert.False((bool?)wire["store"]);
    }

    [Fact]
    public async Task OpenAI_realtime_alias_resolves_on_all_startup_routes()
    {
        const string model = "gpt-realtime-2.1-mini";
        const string id = "openai/" + model + "/cedar";
        await using var host = await Start(request => request.Path == ClientSecrets
            ? FixtureHost.Json("""{"value":"temporary","expires_at":1900000000,"session":{"model":"gpt-realtime-2.1-mini"}}""")
            : new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("answer"),
                Headers = { Location = new Uri("https://api.openai.com/v1/realtime/calls/rtc_1") } });
        using var native = await host.PostAsync(ClientSecrets, $$$"""
            {"session":{"model":"{{{id}}}","audio":{"output":{"voice":"ash","speed":1.1}},"instructions":"concise"}}
            """, Key("openai"));
        Assert.Equal(id, (string?)(await Success(native))["session"]!["model"]);
        using var token = await host.PostAsync($"/api/realtime/token/{id}", "{}", Key("openai"));
        Assert.Equal($"wss://api.openai.com/v1/realtime?model={model}", (string?)(await Success(token))["url"]);
        using var call = await host.PostAsync($"/api/realtime/session/{id}", """{"sdp":"offer","sessionConfig":{"voice":"echo"}}""", Key("openai"));
        Assert.Equal("answer", (string?)(await Success(call))["sdp"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests.Take(2), request =>
        {
            var session = request.Body!["session"]!;
            Assert.Equal(model, (string?)session["model"]);
            Assert.Equal("cedar", (string?)session["audio"]!["output"]!["voice"]);
        });
        Assert.Equal(1.1, (double?)host.Requests.First().Body!["session"]!["audio"]!["output"]!["speed"]);
        var rtc = host.Requests.Last();
        Assert.Equal("/v1/realtime/calls", rtc.Path);
        Assert.Contains($"\"model\":\"{model}\"", rtc.RawBody);
        Assert.Contains("\"voice\":\"cedar\"", rtc.RawBody);

        using var invalid = await host.PostAsync($"/api/realtime/token/openai/{model}/yomna", "{}", Key("openai"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Model_listing_exposes_only_supported_deepl_voice_targets()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            [{"lang":"nl","name":"Dutch","usable_as_target":true},{"lang":"en-US","name":"English","usable_as_target":true},
            {"lang":"fr","usable_as_target":false},{"lang":"NL","usable_as_target":true}]
            """));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.Add("X-DeepL-Key", FixtureKey + ":fx");
        using var result = await host.Client.SendAsync(request);
        var body = await Success(result);
        var ids = body["data"]!.AsArray().Select(m => (string?)m!["id"]).ToArray();
        Assert.Contains("deepl/voice-realtime", ids);
        Assert.Contains("deepl/voice-realtime/translate-to/nl", ids);
        Assert.Contains("deepl/voice-realtime/translate-to/en-US", ids);
        Assert.DoesNotContain("deepl/voice-realtime/translate-to/fr", ids);
        Assert.DoesNotContain("deepl/voice-realtime/translate-to/NL", ids);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("api-free.deepl.com", upstream.Host);
        Assert.Equal("/v3/languages?resource=voice", upstream.Path);
    }

    [Fact]
    public async Task Fish_audio_native_credential_keeps_the_complete_join_response()
    {
        const string native = """{"session_id":"fish-session","transport":"livekit","token":"ticket","livekit_url":"wss://voice.livekit.cloud","expires_at":"2090-01-01T00:00:00Z","max_duration_seconds":60,"future":[null,2]}""";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(native), avianFishAudioLumaAI: true);
        using var response = await host.PostAsync(ClientSecrets, """
            {"model":"fishaudio/agents/demo","providerOptions":{"fishaudio":{"metadata":{"future":[null,true]}}}}
            """, Key("fishaudio"));
        var body = await Success(response);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(native), body["providerMetadata"]!["fishaudio"]));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/agent/sessions", upstream.Path);
        Assert.Equal("demo", (string?)upstream.Body!["agent_id"]);
        Assert.True((bool?)upstream.Body["metadata"]!["future"]![1]);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", FixtureKey);

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddAgentPhone().AddDeepL().AddInworld().AddNapster()
            .AddNiaVoice().AddOpperAI().AddPalabraAI().AddSpeakAI().AddXpectrum(),
            additionalHttpClients: ["agentphone", "deepl", "inworld", "napster", "niavoice", "opperai", "palabraai", "speakai", "xpectrum"]);

    private static async Task<JsonObject> Success(HttpResponseMessage result) => JsonNode.Parse(await GatewayTests.Success(result))!.AsObject();
}
