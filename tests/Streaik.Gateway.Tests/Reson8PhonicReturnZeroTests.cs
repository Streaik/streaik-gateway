using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class Reson8PhonicReturnZeroTests
{
    private static readonly (string, string) Reson8 = ("X-Reson8-Key", "reson-key"), Phonic = ("X-Phonic-Key", "phonic-key"),
        ReturnZero = ("X-ReturnZero-Key", "client:secret+value");
    private const string Transcript = """{"text":"hello","duration_ms":1800,"segments":[{"text":"hello","start_ms":100,"duration_ms":1600,"speaker_id":0,"language":"en","words":[{"text":"hello","start_ms":110,"duration_ms":1200,"confidence":0.9}]}]}""";
    private const string Batch = """{"model":"returnzero/whisper","audio":"QUJD","mediaType":"audio/wav","providerOptions":{"returnzero":{"language":"detect","use_diarization":true}}}""";

    private sealed class Clock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, dueTime >= TimeSpan.FromMinutes(1) ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, bool byok = true, bool allow = false)
        => StartAsync(handler, services => services.AddReson8().AddReturnZero().AddPhonic(byok).AddSingleton<TimeProvider>(new Clock()),
            configureHost: builder =>
            {
                builder.Configuration["Providers:phonic:ApiKey"] = "host-key";
                builder.Configuration["Providers:phonic:AllowOrganizationAccess"] = allow.ToString();
            }, headerAuth: byok, fixtureProviderSettings: false, additionalHttpClients: ["reson8", "phonic", "returnzero"]);

    [Fact]
    public async Task Reson8_upload_preserves_diarization_words_and_chat_result_without_billing()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("api.reson8.dev", r.Host);
            Assert.StartsWith("/v1/speech-to-text/prerecorded?model=rumble-2", r.Path);
            Assert.Equal("ApiKey reson-key", r.Headers["Authorization"]);
            Assert.Equal("ABC", r.RawBody);
            Assert.Equal("application/octet-stream", r.ContentType);
            return Json(Transcript);
        });
        var wire = await GatewayTests.Success(await host.PostAsync("/api/transcriptions", """
            {"model":"reson8/rumble-2","audio":"QUJD","mediaType":"audio/wav","timestampGranularities":["word"],"providerOptions":{"reson8":{"diarize":true,"max_speakers":3,"phrases":["a&b","hi"]}}}
            """, Reson8));
        Assert.Contains("diarize=true", host.Requests.Single().Path);
        Assert.Contains("include_words=true", host.Requests.Single().Path);
        Assert.Contains("phrases=a%26b%2Chi", host.Requests.Single().Path);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal(0.1, (double)body["segments"]![0]!["startSecond"]!);
        Assert.Equal(1.31, (double)body["words"]![0]!["endSecond"]!);
        Assert.Equal(0, (int)body["providerMetadata"]!["reson8"]!["segments"]![0]!["speaker_id"]!);
        Assert.Null(body["usage"]); Assert.Null(body["providerMetadata"]!["gateway"]);
        var chat = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"reson8/rumble-2","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,QUJD"}]}]}
            """, Reson8));
        Assert.Contains("hello", chat); Assert.Contains("tool-output-available", chat);
    }

    [Fact]
    public async Task Only_live_Reson8_models_can_exchange_a_fixed_lifetime_token()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/auth/token", r.Path); Assert.Equal("POST", r.Method); Assert.Null(r.Body);
            Assert.Equal("ApiKey reson-key", r.Headers["Authorization"]);
            return Json("""{"access_token":"temporary","expires_in":600,"token_type":"Bearer"}""");
        });
        const string route = "/api/realtime/token/";
        Assert.False((await host.PostAsync(route + "reson8/rumble-2-flash", "{}", Reson8)).IsSuccessStatusCode);
        Assert.False((await host.PostAsync(route + "returnzero/whisper", "{}", ReturnZero)).IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var response = await host.PostAsync(route + "reson8/resonant-1", "{}", Reson8);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.InRange((long)body["expiresAt"]!, now + 600, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600);
        Assert.Equal("temporary", (string?)body["token"]);
        Assert.Equal("wss://api.reson8.dev/v1/speech-to-text/realtime", (string?)body["url"]);
    }

    [Fact]
    public async Task ReturnZero_authenticates_once_and_polls_the_same_job_internally()
    {
        var polls = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("openapi.vito.ai", r.Host);
            if (r.Path == "/v1/authenticate")
            {
                Assert.Equal("client_id=client&client_secret=secret%2Bvalue", r.RawBody);
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return Json("""{"access_token":"private-jwt","expire_at":4102444800}""");
            }
            Assert.Equal("Bearer private-jwt", r.Headers["Authorization"]);
            if (r.Method == "POST")
            {
                Assert.Equal("/v1/transcribe", r.Path); Assert.Contains("multipart/form-data", r.ContentType);
                Assert.Contains("\"model_name\":\"whisper\"", r.RawBody); Assert.Contains("\"use_diarization\":true", r.RawBody);
                Assert.Contains("ABC", r.RawBody);
                return Json("""{"id":"job_1"}""");
            }
            Assert.Equal("/v1/transcribe/job_1", r.Path);
            return ++polls switch
            {
                1 => Json("""{"id":"job_1","status":"transcribing"}"""),
                2 => Json("{}", HttpStatusCode.TooManyRequests),
                _ => Json("""{"id":"job_1","status":"completed","results":{"utterances":[{"start_at":300,"duration":600,"msg":"Hi","spk":0,"lang":"en"}]}}""")
            };
        });
        var wire = await GatewayTests.Success(await host.PostAsync("/api/transcriptions", Batch, ReturnZero));
        Assert.Equal(5, host.Requests.Count); Assert.DoesNotContain("private-jwt", wire); Assert.DoesNotContain("secret+value", wire);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal("Hi", (string?)body["text"]); Assert.Equal(0.9, (double)body["segments"]![0]!["endSecond"]!);
        Assert.Null(body["usage"]); Assert.Null(body["providerMetadata"]!["gateway"]);
    }

    [Fact]
    public async Task ReturnZero_Sommers_multipart_and_chat_keep_typed_options_and_native_speaker_metadata()
    {
        await using var host = await Start(r => Json(r.Path switch
        {
            "/v1/authenticate" => """{"access_token":"private-jwt","expire_at":4102444800}""",
            "/v1/transcribe" => """{"id":"job_1"}""",
            "/v1/transcribe/job_1" => """{"id":"job_1","status":"completed","results":{"utterances":[{"msg":"Hi","start_at":500,"duration":600,"spk":3,"lang":"ja"}]}}""",
            _ => throw new InvalidOperationException(r.Path)
        }));
        using var form = new MultipartFormDataContent { { new StringContent("returnzero/sommers"), "model" },
            { new StringContent("verbose_json"), "response_format" }, { new StringContent("ja"), "language" },
            { new StringContent("false"), "use_itn" }, { new StringContent("true"), "use_diarization" },
            { new StringContent("{\"spk_count\":4}"), "diarization" }, { new ByteArrayContent([1, 2, 3]), "file", "test.mp3" } };
        var wire = await GatewayTests.Success(await host.PostFormAsync("/v1/audio/transcriptions", form, ReturnZero));
        var body = JsonNode.Parse(wire)!;
        Assert.Equal(0.5, (double)body["segments"]![0]!["start"]!);
        Assert.Equal(3, (int)body["providerMetadata"]!["returnzero"]!["results"]!["utterances"]![0]!["spk"]!);
        Assert.DoesNotContain("private-jwt", wire);
        var upload = host.Requests.Single(r => r.Path == "/v1/transcribe").RawBody;
        Assert.Contains("\"use_itn\":false", upload); Assert.Contains("\"diarization\":{\"spk_count\":4}", upload);
        Assert.Contains("\"language\":\"ja\"", upload); Assert.Contains("\"model_name\":\"sommers\"", upload);
        var chat = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"returnzero/sommers","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,QUJD"}]}]}
            """, ReturnZero));
        Assert.Contains("tool-output-available", chat); Assert.Contains("Hi", chat); Assert.DoesNotContain("private-jwt", chat);
    }

    [Fact]
    public async Task ReturnZero_validates_language_and_stops_on_failed_jobs()
    {
        await using var host = await Start(r => Json(r.Path switch
        {
            "/v1/authenticate" => """{"access_token":"private-jwt","expire_at":4102444800}""",
            "/v1/transcribe" => """{"id":"job_1"}""",
            _ => """{"id":"job_1","status":"failed","error":{"code":"E500","message":"failed"}}"""
        }));
        Assert.False((await host.PostAsync("/api/transcriptions", Batch.Replace("detect", ""), ReturnZero)).IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        Assert.False((await host.PostAsync("/api/transcriptions", Batch, ReturnZero)).IsSuccessStatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Phonic_lists_enabled_agents_without_configuration_and_brokers_start_only_payload()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer phonic-key", r.Headers["Authorization"]);
            if (r.Path == "/v1/agents?project=main") return Json("""{"agents":[{"name":"help","system_prompt":"private"},{"name":"disabled","is_disabled":true}]}""");
            Assert.Equal("/v1/auth/session_token", r.Path); Assert.Single(r.Body!.AsObject()); Assert.Equal(60, (int)r.Body["ttl_seconds"]!);
            return Json("""{"session_token":"ph_session_short","expires_at":4102444800}""");
        });
        var models = await GatewayTests.Success(await host.GetAsync("/v1/models", Phonic));
        Assert.Contains("phonic/phonic-1.1", models); Assert.Contains("phonic/agents/main/help", models);
        Assert.DoesNotContain("private", models); Assert.DoesNotContain("agents/main/disabled", models);
        var token = await GatewayTests.Success(await host.PostAsync("/api/realtime/token/phonic/agents/main/help", "{}", Phonic));
        Assert.Contains("ph_session_short", token); Assert.DoesNotContain("phonic-key", token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_Phonic_credentials_require_operator_consent(bool allow)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer host-key", r.Headers["Authorization"]);
            return Json("""{"session_token":"ph_session_short"}""");
        }, false, allow);
        using var result = await host.PostAsync("/api/realtime/token/phonic/phonic-1.1", "{}");
        Assert.Equal(allow, result.IsSuccessStatusCode); Assert.Equal(allow ? 1 : 0, host.Requests.Count);
    }
}
