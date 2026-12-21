using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class RealtimeProviderTests
{
    [Theory]
    [InlineData("google/gemini-2.5-flash-native-audio-preview", "X-Google-Key", "generativelanguage.googleapis.com", "/v1alpha/auth_tokens", "x-goog-api-key", "fixture", "name", "Constrained")]
    [InlineData("spacexsi/grok-voice-latest", "X-SpaceXSI-Key", "api.x.ai", "/v1/realtime/client_secrets", "Authorization", "Bearer fixture", "value", "grok-voice-latest")]
    [InlineData("assemblyai/universal-3-6-pro", "X-AssemblyAI-Key", "streaming.assemblyai.com", "/v3/token?expires_in_seconds=60", "Authorization", "fixture", "token", "speech_model=universal-3-6-pro")]
    [InlineData("assemblyai/assemblyai-stt-3-7-realtime-agent", "X-AssemblyAI-Key", "streaming.assemblyai.com", "/v3/token?expires_in_seconds=60", "Authorization", "fixture", "token", "speech_model=assemblyai-stt-3-7-realtime-agent")]
    [InlineData("assemblyai/assemblyai-stt-3-7-realtime", "X-AssemblyAI-Key", "streaming.assemblyai.com", "/v3/token?expires_in_seconds=60", "Authorization", "fixture", "token", "speech_model=assemblyai-stt-3-7-realtime")]
    public async Task Temporary_tokens_use_provider_scoped_auth_and_return_no_store(string model, string header, string hostName,
        string path, string authHeader, string expectedAuth, string tokenField, string urlSuffix)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(new JsonObject { [tokenField] = "temporary", ["expires_at"] = 1700000000 }.ToJsonString()),
            liveProviders: true);
        using var response = await host.PostAsync("/api/realtime/token/" + model, "{}", (header, "fixture"), ("X-OpenAI-Key", "not-forwarded"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("temporary", (string?)body["token"]);
        Assert.EndsWith(urlSuffix, (string)body["url"]!);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(hostName, upstream.Host);
        Assert.Equal(path, upstream.Path);
        Assert.Equal(expectedAuth, upstream.Headers[authHeader]);
        Assert.DoesNotContain("X-OpenAI-Key", upstream.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        if (hostName.StartsWith("generativelanguage", StringComparison.Ordinal))
            Assert.Equal("models/" + model.Split('/')[1], (string?)upstream.Body!["bidiGenerateContentSetup"]!["model"]);
    }

    [Theory]
    [InlineData("xai")]
    [InlineData("spacexai")]
    public async Task Retired_provider_prefixes_do_not_route_to_SpaceXSI(string provider)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("{}"), liveProviders: true);
        using var response = await host.PostAsync($"/api/realtime/token/{provider}/grok-voice-latest", "{}", ("X-SpaceXSI-Key", "fixture"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Voice_token_providers_preserve_native_options_without_a_shared_session_translation()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host == "api.x.ai"
            ? FixtureHost.Json("""{"value":"temporary-spacexsi"}""")
            : FixtureHost.Json("""{"name":"auth_tokens/temporary-google"}"""), liveProviders: true);
        using var spacexsi = await host.PostAsync("/api/realtime/token/spacexsi/grok-voice-latest", """
            {"sessionConfig":{"providerOptions":{"spacexsi":{"expires_after":{"seconds":60}}}}}
            """, ("X-SpaceXSI-Key", "fixture"));
        using var google = await host.PostAsync("/api/realtime/token/google/gemini-2.5-flash-native-audio-preview", """
            {"sessionConfig":{"providerOptions":{"google":{"bidiGenerateContentSetup":{"model":"models/gemini-2.5-flash-native-audio-preview",
              "generationConfig":{"responseModalities":["AUDIO"],"speechConfig":{"voiceConfig":{"prebuiltVoiceConfig":{"voiceName":"Puck"}}}},
              "inputAudioTranscription":{},"realtimeInputConfig":{"automaticActivityDetection":{"disabled":true}}}}}}}
            """, ("X-Google-Key", "fixture"));
        Assert.True(spacexsi.Headers.CacheControl?.NoStore);
        Assert.True(google.Headers.CacheControl?.NoStore);
        Assert.Contains("temporary-spacexsi", await GatewayTests.Success(spacexsi));
        Assert.Contains("auth_tokens/temporary-google", await GatewayTests.Success(google));
        var spacexsiRequest = Assert.Single(host.Requests, request => request.Host == "api.x.ai").Body!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"expires_after":{"seconds":60}}"""), spacexsiRequest));
        var googleRequest = Assert.Single(host.Requests, request => request.Host == "generativelanguage.googleapis.com").Body!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"model":"models/gemini-2.5-flash-native-audio-preview",
             "generationConfig":{"responseModalities":["AUDIO"],"speechConfig":{"voiceConfig":{"prebuiltVoiceConfig":{"voiceName":"Puck"}}}},
             "inputAudioTranscription":{},"realtimeInputConfig":{"automaticActivityDetection":{"disabled":true}}}
            """), googleRequest["bidiGenerateContentSetup"]));
    }

    [Theory]
    [InlineData("nova-3", "/v1/listen")]
    [InlineData("aura-2-asteria-en", "/v1/speak")]
    public async Task Deepgram_browser_lease_uses_the_scoped_grant_and_never_returns_the_api_key(string model, string socketPath)
    {
        var token = "temporary";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(new JsonObject { ["access_token"] = token, ["expires_in"] = 30 }.ToJsonString()), media: true);
        var endpoint = $"/api/realtime/token/deepgram/{model}";
        using var response = await host.PostAsync(endpoint, "{}", ("X-Deepgram-Key", "fixture-deepgram"), ("X-OpenAI-Key", "not-forwarded"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("temporary", (string?)body["token"]);
        Assert.Equal($"wss://api.deepgram.com{socketPath}?model={model}", (string?)body["url"]);
        Assert.True((long?)body["expiresAt"] > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/auth/grant", upstream.Path);
        Assert.Equal("Token fixture-deepgram", upstream.Headers["Authorization"]);
        Assert.DoesNotContain("X-OpenAI-Key", upstream.Headers.Keys, StringComparer.OrdinalIgnoreCase);

        token = "fixture-deepgram";
        using var echoedCredential = await host.PostAsync(endpoint, "{}", ("X-Deepgram-Key", token));
        Assert.False(echoedCredential.IsSuccessStatusCode);
        Assert.DoesNotContain(token, await echoedCredential.Content.ReadAsStringAsync());

        using var catalog = await host.GetAsync("/v1/models", ("X-Deepgram-Key", "fixture-deepgram"));
        var models = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        var speech = Assert.Single(models, entry => (string?)entry?["id"] == "deepgram/aura-2-asteria-en");
        Assert.Equal("speech", (string?)speech?["type"]);
        Assert.Contains(speech!["tags"]!.AsArray(), tag => (string?)tag == "realtime");
    }

    [Theory]
    [InlineData("google/gemini-2.5-flash", "X-Google-Key", "/v1beta/openai/chat/completions")]
    [InlineData("spacexsi/grok-4", "X-SpaceXSI-Key", "/v1/chat/completions")]
    public async Task Compatible_chat_providers_keep_the_gateway_wire_shape(string model, string header, string upstreamPath)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"chat-1","object":"chat.completion","created":1,"model":"native","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}]}
            """), liveProviders: true);
        const string route = "/v1/chat/completions";
        using var response = await host.PostAsync(route, GatewayTests.Request(route, model, false).ToJsonString(), (header, "fixture"));
        Assert.Equal(model, (string?)JsonNode.Parse(await GatewayTests.Success(response))!["model"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(upstreamPath, upstream.Path);
        Assert.Equal(model.Split('/')[1], (string?)upstream.Body!["model"]);
        Assert.Equal("Bearer fixture", upstream.Headers["Authorization"]);
    }

    [Fact]
    public async Task OpenAI_transcription_secret_routes_by_nested_model_without_adding_voice_model()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"value":"temporary","expires_at":1999999999,"session":{"type":"transcription","audio":{"input":{"transcription":{"model":"gpt-realtime-transcribe"}}}}}
            """));
        const string path = "/v1/realtime/client_secrets";
        using var response = await host.PostAsync(path, """
            {"session":{"type":"transcription","audio":{"input":{"transcription":{"model":"openai/gpt-realtime-transcribe","language":"en"},"turn_detection":{"type":"server_vad"}}}}}
            """, ("X-OpenAI-Key", "fixture"), ("X-Gladia-Key", "not-forwarded"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("temporary", (string?)body["value"]);
        Assert.Equal(1999999999, (long?)body["expires_at"]);
        Assert.Null(body["session"]!["model"]);
        Assert.Equal("openai/gpt-realtime-transcribe", (string?)body["session"]!["audio"]!["input"]!["transcription"]!["model"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(path, upstream.Path);
        Assert.Equal("Bearer fixture", upstream.Headers["Authorization"]);
        Assert.DoesNotContain("X-Gladia-Key", upstream.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        var session = upstream.Body!["session"]!;
        Assert.Equal("transcription", (string?)session["type"]);
        Assert.Null(session["model"]);
        Assert.Equal("gpt-realtime-transcribe", (string?)session["audio"]!["input"]!["transcription"]!["model"]);
        Assert.Equal("en", (string?)session["audio"]!["input"]!["transcription"]!["language"]);

        using var mismatch = await host.PostAsync(path, """
            {"model":"openai/other","session":{"type":"transcription","audio":{"input":{"transcription":{"model":"openai/gpt-realtime-transcribe"}}}}}
            """, ("X-OpenAI-Key", "fixture"));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OpenAI_live_transcribe_secret_preserves_PCM_languages_and_manual_commit()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"value":"temporary","expires_at":1999999999}"""));
        using var response = await host.PostAsync("/v1/realtime/client_secrets", """
            {"session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"openai/gpt-live-transcribe","languages":["nl"]},"turn_detection":null}}}}
            """, ("X-OpenAI-Key", "fixture"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("temporary", (string?)JsonNode.Parse(await GatewayTests.Success(response))!["value"]);
        var session = Assert.IsType<JsonObject>(Assert.Single(host.Requests).Body!["session"]);
        Assert.False(session.ContainsKey("model"));
        var audio = Assert.IsType<JsonObject>(session["audio"]!["input"]);
        Assert.True(audio.ContainsKey("turn_detection"));
        Assert.Null(audio["turn_detection"]);
        Assert.Equal(24000, (int?)audio["format"]!["rate"]);
        Assert.Equal("gpt-live-transcribe", (string?)audio["transcription"]!["model"]);
        Assert.Equal("nl", (string?)audio["transcription"]!["languages"]![0]);
    }

    [Theory]
    [InlineData(null, "eu.api.gladia.io", false)]
    [InlineData("us", "us.api.gladia.io", false)]
    [InlineData("us", "us.api.gladia.io", true)]
    public async Task Gladia_Connect_advertises_and_provisions_Solaria_3_on_the_provider_region(string? region, string cluster, bool requestOverride)
    {
        (string Name, string Value)[] headers = requestOverride
            ? [("X-Gladia-Key", "test-server-key"), ("X-Gladia-Region", region!)] : [];
        var url = $"wss://{cluster}/v2/live?token=short%2Blived&hint=raw";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""
            {"id":"session-id","url":"{{url}}"}
            """), gladia: true, fixtureProviderSettings: false, headerAuth: requestOverride, configureHost: builder =>
            {
                builder.Configuration["Providers:gladia:ApiKey"] = "test-server-key";
                builder.Configuration["Providers:gladia:Region"] = requestOverride ? "eu" : region;
            });

        using var catalog = await host.GetAsync("/v1/models", headers);
        var models = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "gladia/solaria-1" && (string?)m?["type"] == "transcription"
            && m?["tags"]?.AsArray().Any(tag => (string?)tag == "realtime") != true);
        Assert.Contains(models, m => (string?)m?["id"] == "gladia/solaria-3" && (string?)m?["type"] == "transcription"
            && m?["tags"]?.AsArray().Any(tag => (string?)tag == "realtime") == true);
        using var batchOnly = await host.PostAsync("/api/realtime/token/gladia/solaria-1", "{}", headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, batchOnly.StatusCode);
        using var response = await host.PostAsync("/api/realtime/token/gladia/solaria-3", """
            {"sessionConfig":{"providerOptions":{"gladia":{"model":"solaria-1","callback_url":"https://not-forwarded.example/","end_of_turn":true,"finals":"end_of_turn","messages_config":{"receive_partial_transcripts":true,"receive_lifecycle_events":true},"profile":"precise","language_config":{"languages":["en","nl"],"code_switching":true}}}}}
            """, [.. headers, ("X-OpenAI-Key", "not-forwarded")]);
        var issued = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("session-id", (string?)issued["token"]);
        Assert.Equal(url, (string?)issued["url"]);
        Assert.DoesNotContain("test-server-key", issued.ToJsonString());
        Assert.InRange((long)issued["expiresAt"]!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(cluster, upstream.Host);
        Assert.Equal("/v2/live", upstream.Path);
        Assert.Equal("test-server-key", upstream.Headers["x-gladia-key"]);
        Assert.DoesNotContain("X-OpenAI-Key", upstream.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("solaria-3", (string?)upstream.Body!["model"]);
        Assert.Equal("wav/pcm", (string?)upstream.Body["encoding"]);
        Assert.Equal(16000, (int?)upstream.Body["sample_rate"]);
        Assert.Equal(16, (int?)upstream.Body["bit_depth"]);
        Assert.Equal(1, (int?)upstream.Body["channels"]);
        Assert.Equal("precise", (string?)upstream.Body["profile"]);
        Assert.Equal("nl", (string?)upstream.Body["language_config"]!["languages"]![1]);
        Assert.True((bool?)upstream.Body["language_config"]!["code_switching"]);
        Assert.Equal("end_of_turn", (string?)upstream.Body["finals"]);
        Assert.True((bool?)upstream.Body["end_of_turn"]);
        Assert.Null(upstream.Body["callback_url"]);
    }

    [Theory]
    [InlineData("wss://api.gladia.io/v2/live?token=legacy")]
    [InlineData("wss://eu.api.gladia.io/v2/live?token=one&%74oken=two")]
    [InlineData("wss://eu.api.gladia.io/v2/live?token=%20")]
    [InlineData("wss://eu.api.gladia.io/v2/live?token=test%2Dserver%2Dkey")]
    public async Task Gladia_rejects_non_Connect_or_invalid_leases(string url)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""{"id":"session-id","url":"{{url}}"}"""), gladia: true);
        using var response = await host.PostAsync("/api/realtime/token/gladia/solaria-3", "{}", ("X-Gladia-Key", "test-server-key"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(url, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
    [InlineData(true, HttpStatusCode.BadRequest)]
    public async Task Gladia_rejects_the_removed_region_without_falling_back(bool requestOverride, HttpStatusCode status)
    {
        await using var host = await FixtureHost.StartAsync(gladia: true, fixtureProviderSettings: false, headerAuth: requestOverride,
            configureHost: builder =>
            {
                builder.Configuration["Providers:gladia:ApiKey"] = "fixture";
                if (!requestOverride) builder.Configuration["Providers:gladia:Region"] = "classic";
            });
        var key = ("X-Gladia-Key", "fixture");
        using var response = requestOverride
            ? await host.PostAsync("/api/realtime/token/gladia/solaria-3", "{}", key, ("X-Gladia-Region", "classic"))
            : await host.PostAsync("/api/realtime/token/gladia/solaria-3", "{}");
        Assert.Equal(status, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task OpenAI_native_live_and_existing_client_secret_use_distinct_contracts()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/live/sessions" => FixtureHost.Json("""{"session":{"id":"live_1"},"transport":{"type":"webrtc","sdp":"answer"}}""", HttpStatusCode.Created),
            "/v1/realtime/client_secrets" => FixtureHost.Json("""{"value":"temporary","expires_at":1700000000,"session":{"model":"gpt-realtime"}}"""),
            "/v1/realtime/calls" => SdpAnswer(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var live = await host.PostAsync("/v1/live/sessions", """
            {"session":{"model":"openai/gpt-live-1","instructions":"be concise","input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"earlier"}]}],"delegation":{"type":"responses","responses":{"model":"gpt-5-mini","parallel_tool_calls":false}}},"transport":{"type":"webrtc","sdp":"offer"}}
            """, ("X-OpenAI-Key", "fixture"));
        Assert.Equal(HttpStatusCode.Created, live.StatusCode);
        Assert.True(live.Headers.CacheControl?.NoStore);
        Assert.Equal("answer", (string?)JsonNode.Parse(await GatewayTests.Success(live))!["transport"]!["sdp"]);
        using var secret = await host.PostAsync("/v1/realtime/client_secrets", """{"session":{"model":"openai/gpt-realtime"}}""", ("X-OpenAI-Key", "fixture"));
        Assert.True(secret.Headers.CacheControl?.NoStore);
        Assert.Equal("openai/gpt-realtime", (string?)JsonNode.Parse(await GatewayTests.Success(secret))!["session"]!["model"]);
        Assert.Equal("gpt-live-1", (string?)host.Requests.First().Body!["session"]!["model"]);
        Assert.False((bool?)host.Requests.First().Body!["session"]!["store"]);
        Assert.Equal("earlier", (string?)host.Requests.First().Body!["session"]!["input"]![0]!["content"]![0]!["text"]);
        Assert.Equal("gpt-5-mini", (string?)host.Requests.First().Body!["session"]!["delegation"]!["responses"]!["model"]);
        Assert.Equal("gpt-realtime", (string?)host.Requests.Last().Body!["session"]!["model"]);
        using var webRtc = await host.PostAsync("/api/realtime/session/openai/gpt-realtime", """{"sdp":"offer"}""", ("X-OpenAI-Key", "fixture"));
        Assert.True(webRtc.Headers.CacheControl?.NoStore);
        var result = JsonNode.Parse(await GatewayTests.Success(webRtc))!;
        Assert.Equal("call_1", (string?)result["sessionId"]);
        Assert.Equal("answer", (string?)result["sdp"]);

        static HttpResponseMessage SdpAnswer()
        {
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("answer") };
            response.Headers.Location = new Uri("/v1/realtime/calls/call_1", UriKind.Relative);
            return response;
        }
    }

    [Theory]
    [InlineData("/api/realtime/token/openai/gpt-realtime", "token", "expiresAt", """
        {"sessionConfig":{"providerOptions":{"openai":{"audio":{"input":{"turn_detection":null}}}}}}
        """)]
    [InlineData("/v1/realtime/client_secrets", "value", "expires_at", """
        {"expires_after":{"anchor":"created_at","seconds":120},"session":{"type":"realtime","model":"openai/gpt-realtime","audio":{"input":{"turn_detection":null}}}}
        """)]
    public async Task OpenAI_conversation_tokens_preserve_settings_and_scope_auth(string endpoint, string tokenField, string expiryField, string body)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"value":"temporary","expires_at":1999999999}"""));
        using var response = await host.PostAsync(endpoint, body, ("X-OpenAI-Key", "fixture"), ("X-Gladia-Key", "unrelated"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("temporary", (string?)result[tokenField]);
        Assert.Equal(1999999999L, (long?)result[expiryField]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/realtime/client_secrets", upstream.Path);
        Assert.Equal("Bearer fixture", upstream.Headers["Authorization"]);
        Assert.DoesNotContain("X-Gladia-Key", upstream.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        var session = upstream.Body!["session"]!;
        Assert.Equal("gpt-realtime", (string?)session["model"]);
        Assert.Equal("realtime", (string?)session["type"]);
        var audio = Assert.IsType<JsonObject>(session["audio"]!["input"]);
        Assert.True(audio.ContainsKey("turn_detection"));
        Assert.Null(audio["turn_detection"]);
        if (tokenField == "value") Assert.Equal(120, (int?)upstream.Body!["expires_after"]!["seconds"]);
    }
}
