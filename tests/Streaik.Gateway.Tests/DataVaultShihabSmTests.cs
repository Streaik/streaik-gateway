using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class DataVaultShihabSmTests
{
    private static readonly (string, string) Vault = ("x-datavault-key", "vault-fixture");
    private static readonly (string, string) Shihab = ("x-shihab-key", "shk_live_fixture");
    private static readonly (string, string) Sm = ("x-sm-key", "sm-fixture");
    private const string Token = "/api/realtime/token/shihab/shihab-asr-v1";
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, dataVaultShihabSm: true);
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_requires_credentials_and_explicit_capabilities()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.datavault.com.pk", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"unknown-embed"},{"id":"disabled","type":"language","active":false},
                {"id":"dual","supported_endpoints":["/v1/chat/completions","/v1/embeddings"]}]}
                """),
            ("api.shihab.co.uk", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"shihab-asr-v1","type":"asr","languages":["ar","ar-PS"],"dialects":["ps","jo"],"modes":["prerecorded","streaming"],
                 "pricing":{"streaming_per_min_usd":"0.018"}}, {"id":"shihab-tts-v1","type":"tts","modes":["speak"],"formats":null,
                 "pricing":null,"voices":[{"id":"ps-female","name":"Leen","dialect":"ps"},{"id":"new-voice"}]}]}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unkeyed);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Shihab, Sm, Vault);
        var models = (await Read(response))["data"]!.AsArray();
        var vault = models.Where(m => ((string)m!["id"]!).StartsWith("datavault/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, vault.Length);
        Assert.All(vault, m => Assert.Equal("datavault/dual", (string?)m!["id"]));
        Assert.Equal(new[] { "embedding", "language" }, vault.Select(m => (string)m!["type"]!).Order());
        var asr = models.Single(m => (string?)m!["id"] == "shihab/shihab-asr-v1")!;
        Assert.Equal("realtime", (string?)asr["tags"]![0]);
        Assert.Null(asr["providerMetadata"]);
        var details = (string)asr["description"]!;
        Assert.Contains("ar-PS", details);
        Assert.Contains("ps, jo", details);
        Assert.Contains("0.018", details);
        Assert.Contains(models, m => (string?)m!["id"] == "shihab/shihab-tts-v1/new-voice");
        Assert.Equal(7, models.Count(m => ((string)m!["id"]!).StartsWith("sm/", StringComparison.Ordinal)));
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Vault_preserves_streamed_tools_and_embedding_usage()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/chat/completions" => FixtureHost.Sse(
                """{"id":"a","object":"chat.completion.chunk","created":1,"model":"fixture","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"c","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
                """{"id":"a","object":"chat.completion.chunk","created":1,"model":"fixture","choices":[],"usage":{"prompt_tokens":17,"completion_tokens":5,"total_tokens":22}}""", "[DONE]"),
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"fixture","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":4,"total_tokens":4}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"datavault/fixture","messages":[{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true},
            "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """, Vault);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("lookup", wire);
        Assert.Contains("\"total_tokens\":22", wire);
        Assert.Equal("lookup", (string?)Assert.Single(host.Requests).Body!["tools"]![0]!["function"]!["name"]);
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"datavault/fixture","input":"test"}""", Vault);
        Assert.Equal(4, (int?)(await Read(embedding))["usage"]!["total_tokens"]);
        Assert.All(host.Requests, r => { Assert.Equal("Bearer vault-fixture", r.Headers["Authorization"]); Assert.Equal("fixture", (string?)r.Body!["model"]); });
    }

    [Fact]
    public async Task Shihab_grants_only_scoped_short_lived_secrets()
    {
        await using var host = await Start(r => FixtureHost.Json(JsonSerializer.Serialize(new { token = "sht_fixture", expires_at = DateTimeOffset.UtcNow.AddSeconds(60), ttl_seconds = 60 })));
        using var grant = await host.PostAsync(Token, "{}", Shihab);
        var result = await Read(grant);
        Assert.True(grant.Headers.CacheControl?.NoStore);
        Assert.Equal("sht_fixture", (string?)result["token"]);
        Assert.Equal("wss://api.shihab.co.uk/v1/listen/stream", (string?)result["url"]);
        Assert.DoesNotContain(Shihab.Item2, result.ToJsonString());
        using var invalid = await host.PostAsync(Token, """{"sessionConfig":{"providerOptions":{"shihab":{"ttl_seconds":29}}}}""", Shihab);
        using var tts = await host.PostAsync("/api/realtime/token/shihab/shihab-tts-v1", "{}", Shihab);
        using var sm = await host.PostAsync("/api/realtime/token/sm/sm-asr-v1", "{}", Sm);
        Assert.False(invalid.IsSuccessStatusCode || tts.IsSuccessStatusCode || sm.IsSuccessStatusCode);
        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1/auth/grant", request.Path);
        Assert.Equal(60, (int?)request.Body!["ttl_seconds"]);
        Assert.Equal("Bearer " + Shihab.Item2, request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("shk_live_fixture", 60)]
    [InlineData("shk_live_other", 60)]
    [InlineData("sht_expired", -5)]
    [InlineData("sht_unbounded", 9000)]
    public async Task Invalid_grants_fail_closed(string token, int lifetime)
    {
        await using var host = await Start(_ => FixtureHost.Json(JsonSerializer.Serialize(new { token, expires_at = DateTimeOffset.UtcNow.AddSeconds(lifetime) })));
        using var response = await host.PostAsync(Token, "{}", Shihab);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(token, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Listen_preserves_segment_speakers_and_actual_usage_without_account_calls()
    {
        await using var host = await Start(r => FixtureHost.Json("""
            {"request_id":"req_x","transcript":"hello","duration":12.48,"language":"ar","diarization":"ok",
            "segments":[{"start":0,"end":12.48,"text":"hello","speaker":0}],"usage":{"audio_seconds":12.48,"billed_seconds":13,"cost_usd":"0.0027"}}
            """));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"shihab/shihab-asr-v1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"shihab":{"diarize":true,"language":"ar-PS","tag":["a&b","b"]}}}
            """, Shihab);
        var result = await Read(response);
        Assert.Equal(13, (int?)result["usage"]!["billed_seconds"]);
        Assert.Equal(0.0027m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(0, (int?)result["providerMetadata"]!["shihab"]!["segments"]![0]!["speaker"]);
        using var invalid = await host.PostAsync("/api/transcriptions", """
            {"model":"shihab/shihab-asr-v1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"shihab":{"diarize":true,"timestamps":"none"}}}
            """, Shihab);
        Assert.False(invalid.IsSuccessStatusCode);
        var request = Assert.Single(host.Requests);
        Assert.Equal("audio/wav", request.ContentType);
        Assert.Equal("/v1/listen?model=shihab-asr-v1&language=ar-PS&diarize=true&tag=a%26b&tag=b", request.Path);
    }

    [Fact]
    public async Task Shihab_chat_uses_native_audio_and_preserves_provider_tool_results()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("api.shihab.co.uk", r.Host);
            Assert.Equal("/v1/listen?model=shihab-asr-v1", r.Path);
            return FixtureHost.Json("""{"transcript":"hello","usage":{"audio_seconds":0.6,"billed_seconds":1,"cost_usd":"0.0002"}}""");
        });
        const string input = """
            {"model":"shihab/shihab-asr-v1","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """;
        using var inline = await host.PostAsync("/api/chat", input, Shihab);
        var wire = await GatewayTests.Success(inline);
        Assert.Contains("transcribe_audio", wire);
        Assert.Contains("hello", wire);
        Assert.Contains("billed_seconds", wire);
        const string url = "https://example.test/clip.wav";
        using var linked = await host.PostAsync("/api/chat", input.Replace("data:audio/wav;base64,AQID", url), Shihab);
        await GatewayTests.Success(linked);
        Assert.Equal(url, (string?)host.Requests.Last().Body!["url"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Speech_preserves_native_headers_actual_cost_voice_and_dialect_defaults()
    {
        await using var host = await Start(r =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            response.Content.Headers.ContentType = new("audio/mpeg");
            if (r.Path == "/v1/speak")
            {
                response.Headers.Add("X-Characters", "2"); response.Headers.Add("X-Cost-Usd", "0.00007");
                response.Headers.Add("X-Sample-Rate", "44100"); response.Headers.Add("X-Voice", "ps-female");
            }
            else { Assert.Equal("/v1/tts/audio/speech", r.Path); response.Headers.Add("X-Normalized", "false"); }
            return response;
        });
        using var spoken = await host.PostAsync("/api/speech", """{"model":"shihab/shihab-tts-v1/ps-female","text":" hi "}""", Shihab);
        var result = await Read(spoken);
        Assert.Equal(2, (int?)result["usage"]!["characters"]);
        Assert.Equal(0.00007m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(44100, (int?)result["providerMetadata"]!["shihab"]!["sampleRate"]);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("hi", (string?)sent["text"]);
        Assert.Equal("ps-female", (string?)sent["voice"]);
        using var sm = await host.PostAsync("/api/speech", """{"model":"sm/sm-tts-v1","text":"hi","providerOptions":{"sm":{"dialect":"ar-egyptian","normalize":false}}}""", Sm);
        var reply = await Read(sm);
        Assert.Null(reply["providerMetadata"]!["gateway"]);
        var body = host.Requests.Last().Body!;
        Assert.Null(body["voice"]); Assert.Null(body["model"]);
        Assert.Equal("ar-egyptian", (string?)body["dialect"]);
        Assert.False((bool?)body["normalize"]);
        using var chat = await host.PostAsync("/api/chat", """{"model":"sm/sm-tts-v1/sherine","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Sm);
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Equal("sherine", (string?)host.Requests.Last().Body!["voice"]);
    }

    [Fact]
    public async Task Shihab_stream_uses_reported_pcm_rate_and_finishes_with_native_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("pcm", (string?)r.Body!["format"]);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            response.Content.Headers.ContentType = new("audio/pcm");
            response.Headers.Add("X-Sample-Rate", "44100");
            response.Headers.Add("X-Characters", "2");
            response.Headers.Add("X-Cost-Usd", "0.00006");
            return response;
        });
        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"shihab/shihab-tts-v1","text":[{"type":"text","text":"hi"}],"outputFormat":{"type":"pcm"}}
            """, Shihab);
        var frames = (await GatewayTests.Success(stream)).Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        Assert.Equal(44100, (int?)frames.Single(frame => (string?)frame["type"] == "audio")["audioFormat"]!["rate"]);
        Assert.Equal(2, (int?)frames[^1]["usage"]!["inputCharacters"]);
        Assert.Equal(0.00006m, (decimal?)frames[^1]["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Sm_preserves_actual_model_fallback_and_v1_diarization()
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/asr/transcribe") return FixtureHost.Json("""
                {"segments":[{"text":"hello","speaker":"A","start_time":0,"end_time":1.2,"words":[{"word":"hello","start_time":0,"end_time":1,"confidence":0.9}]}]}
                """);
            Assert.Equal("/v1/asr/audio/transcriptions", r.Path);
            var response = FixtureHost.Json("""{"text":"hello","model":"sm-asr-v1","model_version":"v1","model_id":0}""");
            response.Headers.Add("X-Model-Warning", "fallback");
            return response;
        });
        using var normal = await host.PostAsync("/api/transcriptions", """{"model":"sm/sm-asr-v2","audio":"AQID","mediaType":"audio/wav"}""", Sm);
        var native = (await Read(normal))["providerMetadata"]!["sm"]!;
        Assert.Contains("sm-asr-v2", Assert.Single(host.Requests).RawBody!);
        Assert.Equal("sm-asr-v1", (string?)native["model"]);
        Assert.Equal("fallback", (string?)native["headers"]!["X-Model-Warning"]);
        const string input = """{"model":"sm/sm-asr-v1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"sm":{"diarize":true}}}""";
        using var diarized = await host.PostAsync("/api/transcriptions", input, Sm);
        var result = await Read(diarized);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal("A", (string?)result["providerMetadata"]!["sm"]!["segments"]![0]!["speaker"]);
        Assert.Null(result["providerMetadata"]!["gateway"]);
        using var invalid = await host.PostAsync("/api/transcriptions", input.Replace("v1", "v2"), Sm);
        Assert.False(invalid.IsSuccessStatusCode);
        Assert.Equal(2, host.Requests.Count);
    }
}
