using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class GiggyModulateTests
{
    private const string PublicVoice = "11111111-2222-4333-8444-555555555555", PrivateVoice = "22222222-3333-4444-8555-666666666666";
    private const string Generation = "33333333-4444-4555-8666-777777777777", ModulateModel = "modulate/velma-2-stt-batch";
    private static readonly (string, string) GiggyKey = ("X-Giggy-Key", "giggy_sk_fixture_a"), ModulateKey = ("X-Modulate-Key", "modulate-fixture");

    [Theory]
    [InlineData("giggy-stt", "stt", "audio/transcriptions")]
    [InlineData("giggyspeech/" + PublicVoice, "tts", "text-to-speech/" + PublicVoice + "/stream-input")]
    public async Task Broker_issues_one_scope_and_no_store_lease(string model, string scope, string socket)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/realtime/client-secrets", request.Path);
            Assert.Equal(GiggyKey.Item2, request.Headers["xi-api-key"]);
            Assert.Equal(60, (int?)request.Body!["ttl_seconds"]);
            Assert.Equal(scope, (string?)Assert.Single(request.Body["scopes"]!.AsArray()));
            return FixtureHost.Json($$"""{"client_secret":"giggy_ephemeral_fixture","expires_at":"{{DateTimeOffset.UtcNow.AddSeconds(60):O}}","scopes":["{{scope}}"]}""", HttpStatusCode.Created);
        });
        using var response = await host.PostAsync("/api/realtime/token/giggy/" + model, "{}", GiggyKey);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await Body(response);
        Assert.Equal("giggy_ephemeral_fixture", (string?)result["token"]);
        Assert.Equal("wss://api.giggy.ai/v1/" + socket, (string?)result["url"]);
        using var spoof = await host.PostAsync("/api/realtime/token/giggy/" + model,
            """{"sessionConfig":{"providerOptions":{"giggy":{"scopes":["tts","stt"]}}}}""", GiggyKey);
        Assert.Equal(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Catalog_does_not_share_private_voices_between_keys()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/voices?limit=100&offset=0" => Voices(PublicVoice, "Public voice"),
            "/v1/my-voices?limit=20&offset=0" when request.Headers["xi-api-key"] == GiggyKey.Item2 => Voices(PrivateVoice, "Private voice"),
            "/v1/my-voices?limit=20&offset=0" => FixtureHost.Json("""{"voices":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.GetAsync("/v1/models", GiggyKey, ModulateKey);
        var firstModels = (await Body(first))["data"]!.AsArray();
        Assert.Contains(firstModels, model => (string?)model!["id"] == "giggy/giggyspeech/" + PublicVoice);
        Assert.Contains(firstModels, model => (string?)model!["id"] == "giggy/giggyspeech/" + PrivateVoice);
        Assert.Contains(firstModels, model => (string?)model!["id"] == ModulateModel && (string?)model["type"] == "transcription");
        using var second = await host.GetAsync("/v1/models", ("X-Giggy-Key", "giggy_sk_fixture_b"));
        Assert.True(second.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(PrivateVoice, await GatewayTests.Success(second));

        static HttpResponseMessage Voices(string id, string name) => FixtureHost.Json($$"""{"voices":[{"voice_id":"{{id}}","name":"{{name}}"}]}""");
    }

    [Fact]
    public async Task Giggy_native_jobs_fetch_artifacts_without_credentials()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example.net")
            {
                Assert.DoesNotContain(request.Headers, header => header.Key.EndsWith("key", StringComparison.OrdinalIgnoreCase) || header.Key == "Authorization");
                return request.Path.StartsWith("/result.json", StringComparison.Ordinal)
                    ? FixtureHost.Json("""{"text":"","audio_duration_ms":1000,"languages":[]} """)
                    : new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
            }
            Assert.Equal(GiggyKey.Item2, request.Headers["xi-api-key"]);
            if (request.Path == "/v1/text-to-speech")
            {
                Assert.Equal(PublicVoice, (string?)request.Body!["voice_id"]);
                Assert.Equal("batch", (string?)request.Body["mode"]);
                var speech = new HttpResponseMessage(HttpStatusCode.SeeOther) { Headers = { Location = new("https://media.example.net/output.mp3?sig=private") } };
                speech.Headers.Add("character-cost", "20");
                return speech;
            }
            if (request.Path.StartsWith("/v1/audio/transcriptions?", StringComparison.Ordinal))
            {
                Assert.Contains("mode=batch", request.Path);
                Assert.Contains("content_retention_12h=false", request.Path);
                Assert.Equal("audio/wav", request.ContentType);
                var admission = FixtureHost.Json($$"""{"generation":{"generation_uuid":"{{Generation}}","status":"queued"} }""", HttpStatusCode.Accepted);
                admission.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return admission;
            }
            Assert.Equal("/v1/generations/" + Generation, request.Path);
            return FixtureHost.Json($$"""{"generation":{"generation_uuid":"{{Generation}}","status":"completed","credits_deducted":1,"result":{"url":"https://media.example.net/result.json?sig=private"} } }""");
        });
        using var speech = await host.PostAsync("/api/speech", $$"""{"model":"giggy/giggyspeech/{{PublicVoice}}","text":"These are test words.","providerOptions":{"giggy":{"mode":"batch"} } }""", GiggyKey);
        Assert.Equal(0.00025m, (decimal?)(await Body(speech))["providerMetadata"]?["gateway"]?["cost"]);
        using var stt = await host.PostAsync("/api/transcriptions", """
            {"model":"giggy/giggy-stt","mediaType":"audio/wav","audio":"AQID","providerOptions":{"giggy":{"mode":"batch","privacy":{"content_retention_12h":false}}}}
            """, GiggyKey);
        var result = await Body(stt);
        Assert.Equal("", (string?)result["text"]);
        Assert.Equal(1d, (double?)result["durationInSeconds"]);
        Assert.DoesNotContain("sig=", result.ToJsonString());
        Assert.Single(host.Requests, request => request.Method == "POST" && request.Path.StartsWith("/v1/audio/transcriptions?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Modulate_preserves_config_and_utterances_and_estimates_the_call_floor()
    {
        var usage = new UsageProbe();
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/velma-2-stt-batch", request.Path);
            Assert.Equal(ModulateKey.Item2, request.Headers["X-API-Key"]);
            Assert.Contains("name=upload_file", request.RawBody);
            Assert.Contains("Content-Type: application/json", request.RawBody);
            Assert.Contains("\"custom_terms\":[\"Velma\"]", request.RawBody);
            Assert.Contains("name=speaker_diarization\r\n\r\nfalse", request.RawBody);
            return FixtureHost.Json("""
                {"text":"Hello","duration_ms":1500,"utterances":[{"text":"Hello","start_ms":100,"duration_ms":900,"speaker":1,"language":"en","emotion":null,"accent":null,"deepfake_score":null}]}
                """);
        }, usage);
        using var response = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"{{ModulateModel}}","mediaType":"audio/wav","audio":"AQID","providerOptions":{"modulate":{"speaker_diarization":false,"config":{"custom_terms":["Velma"]} } } }
            """, ModulateKey);
        var result = await Body(response);
        Assert.Equal(1.5, (double?)result["durationInSeconds"]);
        Assert.Equal(0.1, (double?)result["segments"]?[0]?["startSecond"]);
        Assert.Equal(1, (int?)result["providerMetadata"]?["modulate"]?["utterances"]?[0]?["speaker"]);
        Assert.Equal(0.00014m, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);
        var row = await usage.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0.00014m, row.Cost);
        Assert.Equal("{\"audio_seconds\":1.5}", row.Usage.GetRawText());
        Assert.Equal(1, usage.Count);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, UsageProbe? usage = null)
        => FixtureHost.StartAsync(reply, configure: services =>
        {
            services.AddGiggy().AddModulate();
            if (usage is null) return;
            services.AddSingleton<IUsageWriter>(usage);
            services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
            services.AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["giggy", "giggy-assets", "modulate"], configureApp: app => app.Use((context, next) =>
        {
            if (usage is not null) context.User = new(new ClaimsIdentity([new("tid", PublicVoice), new("oid", PrivateVoice)], "test"));
            return next(context);
        }));

    private sealed class UsageProbe : IUsageWriter
    {
        public int Count;
        public TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            First.TrySetResult(record);
            return Task.CompletedTask;
        }
    }
}
