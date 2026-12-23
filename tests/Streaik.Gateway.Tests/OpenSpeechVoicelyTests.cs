using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class OpenSpeechVoicelyTests
{
    private static readonly (string, string) Open = ("X-OpenSpeech-Key", "openspeech-fixture");
    private static readonly (string, string) Voicely = ("X-Voicely-Key", "vly_live_fixture");
    private static readonly (string, string) Recording = ("Idempotency-Key", "85219A35-32C7-41C9-8908-180BBF91385A");
    private static readonly byte[] AudioBytes = [1, 2, 3, 4];

    [Fact]
    public async Task Discovery_keeps_native_engines_and_only_supported_voice_pairs()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.tryvoicely.com", request.Host);
            Assert.Equal(Voicely.Item2, request.Headers["xi-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return request.Path switch
            {
                "/v1/models" => FixtureHost.Json("""
                    [{"model_id":"voicely-flash-v1","name":"Voicely Classic"},
                     {"model_id":"voicely-tts-narration-v1","name":"Voicely Narration"}]
                    """),
                "/v1/voices" => FixtureHost.Json("""
                    {"voices":[{"voice_id":"vly_f02","name":"Female 02","available_for_models":["voicely-flash-v1"]},
                        {"voice_id":"vly_m05","name":"Male 05","available_for_models":["voicely-tts-narration-v1","missing"]}]}
                    """),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var response = await host.GetAsync("/v1/models", Open, Voicely);
        var catalog = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var ids = catalog.Select(row => (string)row!["id"]!).ToArray();
        Assert.Equal(19, ids.Count(id => id.StartsWith("openspeech/") && id.Count(c => c == '/') == 1));
        Assert.Equal(8, ids.Count(id => id.StartsWith("openspeech/kokoro-82m/")));
        Assert.Contains("openspeech/inworld-realtime-tts-2/preset", ids);
        Assert.Contains("openspeech/kokoro-82m/bf_emma", ids);
        Assert.Contains("voicely/voicely-flash-v1/vly_f02", ids);
        Assert.Contains("voicely/voicely-tts-narration-v1/vly_m05", ids);
        Assert.DoesNotContain("voicely/voicely-tts-narration-v1/vly_f02", ids);
        Assert.DoesNotContain(catalog.Where(row => (string?)row!["owned_by"] is "openspeech" or "voicely"),
            row => row!["tags"]?.ToJsonString().Contains("realtime", StringComparison.Ordinal) == true);
        using var without = await host.GetAsync("/v1/models");
        var anonymous = await GatewayTests.Success(without);
        Assert.DoesNotContain("openspeech/", anonymous);
        Assert.DoesNotContain("voicely/", anonymous);
    }

    [Fact]
    public async Task OpenSpeech_polls_then_downloads_only_from_authenticated_endpoint()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("app.openspeech.dev", request.Host);
            Assert.Equal("Bearer " + Open.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("xi-api-key"));
            if (request.Method == "POST")
            {
                Assert.Equal("/api/generate", request.Path);
                Assert.Equal(Recording.Item2, request.Headers["Idempotency-Key"]);
                Assert.True(JsonNode.DeepEquals(request.Body, JsonNode.Parse("""
                    {"model":"kokoro-82m","text":"Every story starts with a voice.","voice":"bf_emma","catalogVersion":"2026-09-20.1"}
                    """)));
                return FixtureHost.Json("""{"id":"job+1","status":"processing"}""", HttpStatusCode.Accepted);
            }
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            return request.Path switch
            {
                "/api/generate?id=job%2B1" => Job(),
                "/api/audio?id=job%2B1" => Audio("audio/wav"),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"openspeech/kokoro-82m/bf_emma","text":"Every story starts with a voice.","outputFormat":"mp3",
             "providerOptions":{"openspeech":{"catalogVersion":"2026-09-20.1"}}}
            """, Open, Recording, Voicely);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQIDBA==", wire);
        Assert.Contains("\"format\":\"wav\"", wire);
        Assert.DoesNotContain("private.example", wire);
        Assert.Equal(new[] { "POST", "GET", "GET" }, host.Requests.Select(request => request.Method));
    }

    [Fact]
    public async Task OpenSpeech_replays_unchanged_legacy_shape_and_does_not_resubmit_an_expired_download()
    {
        await using var host = await Start(request => request.Method == "POST" ? Job() : new(HttpStatusCode.Gone));
        for (var i = 0; i < 2; i++)
        {
            using var response = await host.PostAsync("/v1/audio/speech", """
                {"model":"openspeech/elevenlabs-v3","input":"Hello"}
                """, Open, Recording);
            Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        }
        var posts = host.Requests.Where(request => request.Method == "POST").ToArray();
        Assert.Equal(2, posts.Length);
        Assert.All(posts, post =>
        {
            Assert.Equal(Recording.Item2, post.Headers["Idempotency-Key"]);
            Assert.True(JsonNode.DeepEquals(post.Body, JsonNode.Parse("""{"model":"elevenlabs-v3","text":"Hello"}""")));
        });
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task OpenSpeech_chat_uses_existing_tool_result_and_generates_a_uuid_if_absent()
    {
        await using var host = await Start(request =>
        {
            if (request.Method != "POST") return Audio("audio/mpeg");
            Assert.True(Guid.TryParseExact(request.Headers["Idempotency-Key"], "D", out _));
            return Job();
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"openspeech/elevenlabs-v3","messages":[{"role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, Open);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("\"mimeType\":\"audio/mpeg\"", wire);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.BadGateway)]
    public async Task OpenSpeech_never_downloads_or_resubmits_after_a_create_error_or_failed_job(HttpStatusCode upstream, HttpStatusCode expected)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("POST", request.Method);
            return FixtureHost.Json(upstream == HttpStatusCode.OK
                ? """{"id":"job-1","status":"failed","error":"Generation failed"}"""
                : """{"error":{"message":"Recording could not be started"}}""", upstream);
        });
        using var response = await host.PostAsync("/api/speech", """{"model":"openspeech/kokoro-82m","text":"Hello"}""", Open, Recording);
        Assert.Equal(expected, response.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task OpenSpeech_rejects_controls_the_provider_does_not_apply_before_a_paid_submission()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Synthesis must not be submitted."));
        using var response = await host.PostAsync("/api/speech", """{"model":"openspeech/kokoro-82m","text":"Hello","speed":1.5}""", Open);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("/api/speech", "text", "", false)]
    [InlineData("/api/speech/stream", "text", "/stream", true)]
    [InlineData("/v1/audio/speech", "input", "/stream", true)]
    public async Task Voicely_preserves_native_settings_and_streams_requested_format(string route, string inputName, string suffix, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/text-to-speech/vly_f02" + suffix + "?output_format=pcm_16000", request.Path);
            Assert.Equal(Voicely.Item2, request.Headers["xi-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("same|turn", request.Headers["Idempotency-Key"]);
            Assert.True(JsonNode.DeepEquals(request.Body, JsonNode.Parse("""
                {"model_id":"voicely-tts-narration-v1","text":"Hello","language_code":"vly-lang:swedish","webhook":false,"seed":0}
                """)));
            var result = Audio("audio/pcm");
            result.Headers.Add("X-Voicely-Ignored-Parameters", "seed");
            result.Headers.Add("X-Voicely-Voice-Used", "vly_f02");
            result.Headers.Add("Set-Cookie", "do-not-forward");
            return result;
        });
        var serializedText = route == "/api/speech/stream" ? """[{"type":"text","text":"Hello"}]""" : "\"Hello\"";
        var streamFormat = route == "/v1/audio/speech" && stream ? "\"audio\"" : "null";
        using var response = await host.PostAsync(route, $$$"""
            {"model":"voicely/voicely-tts-narration-v1/vly_f02","{{{inputName}}}":{{{serializedText}}},
             "providerOptions":{"voicely":{"output_format":"pcm_16000","language_code":"vly-lang:swedish","webhook":false,"seed":0}},
             "stream_format":{{{streamFormat}}}
            }
            """, Voicely, ("Idempotency-Key", "same|turn"), Open);
        if (route == "/v1/audio/speech")
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(AudioBytes, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("16000", response.Headers.GetValues("X-Sample-Rate").Single());
            Assert.Equal("vly_f02", response.Headers.GetValues("X-Voicely-Voice-Used").Single());
        }
        else
        {
            var wire = await GatewayTests.Success(response);
            Assert.Contains("AQIDBA==", wire);
            Assert.Contains("Ignored-Parameters", wire, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Voicely ignored: seed", wire);
            if (stream)
            {
                Assert.Contains("\"rate\":16000", wire);
                Assert.Contains("\"type\":\"finish\"", wire);
            }
        }
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Voicely_errors_keep_status_and_retry_after_without_automatic_retry_or_fallback()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/text-to-speech/vly_f02/stream", request.Path);
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            var error = FixtureHost.Json("""{"detail":{"message":"Try later"},"code":"request_in_progress"}""", HttpStatusCode.Conflict);
            error.Headers.RetryAfter = new(TimeSpan.FromSeconds(5));
            return error;
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"voicely/voicely-flash-v1","voice":"vly_f02","text":[{"type":"text","text":"Hello"}]}
            """, Voicely);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        Assert.Contains("request_in_progress", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Voicely_forwards_chunks_before_eof_and_only_finishes_after_a_clean_eof(bool interrupted)
    {
        var pipe = new Pipe();
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/text-to-speech/vly_f02/stream", request.Path);
            return new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new("audio/mpeg") } } };
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/speech/stream")
        {
            Content = new StringContent("""{"model":"voicely/voicely-flash-v1/vly_f02","text":[{"type":"text","text":"Hello"}]}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Voicely.Item1, Voicely.Item2);
        await pipe.Writer.WriteAsync(AudioBytes, deadline.Token);
        try
        {
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            string? line;
            do { line = await reader.ReadLineAsync(deadline.Token); }
            while (line is not null && !line.Contains("AQIDBA==", StringComparison.Ordinal));
            Assert.NotNull(line);
            await pipe.Writer.CompleteAsync(interrupted ? new IOException("truncated upstream audio") : null);
            var remaining = await reader.ReadToEndAsync(deadline.Token);
            Assert.Equal(!interrupted, remaining.Contains("\"type\":\"finish\"", StringComparison.Ordinal));
        }
        finally { await pipe.Writer.CompleteAsync(); }
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddOpenSpeech().AddVoicely(), additionalHttpClients: ["openspeech", "voicely"]);

    private static HttpResponseMessage Job() => FixtureHost.Json("""
        {"id":"job+1","status":"succeeded","audioUrl":"https://private.example/download?token=private"}
        """);

    private static HttpResponseMessage Audio(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent(AudioBytes) { Headers = { ContentType = new(mime) } } };
}
