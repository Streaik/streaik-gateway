using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class EverlitTabblyTests
{
    private static readonly (string, string) Everlit = ("X-Everlit-Key", "api_everlit_fixture");
    private static readonly (string, string) Tabbly = ("X-Tabbly-Key", "ttsk_tabbly_fixture");
    private static readonly (string, string) Idempotency = ("Idempotency-Key", "same-narration");

    [Fact]
    public async Task Discovery_pages_Everlit_and_does_not_share_clones_between_keys()
    {
        await using var host = await Start(request => request switch
        {
            { Host: "api.everlit.audio", Path: "/v1/voices?limit=200" } => FixtureHost.Json("""
                {"data":[{"id":"669","name":"Narrator","owned_by":"everlit","status":"active"},
                {"id":"removed","status":"removed"}],"has_more":true}
                """),
            { Host: "api.everlit.audio", Path: "/v1/voices?limit=200&starting_after=removed" } =>
                request.Headers["Authorization"] == "Bearer " + Everlit.Item2
                    ? FixtureHost.Json("""{"data":[{"id":"TenantVoice","owned_by":"publisher","status":"active"}],"has_more":false}""")
                    : FixtureHost.Json("""{"data":[{"id":"OtherVoice","owned_by":"publisher","status":"active"}],"has_more":false}"""),
            { Host: "tts.tabbly.io", Path: "/v1/models" } => FixtureHost.Json("""{"data":[{"id":"tabbly-tts-1"}]}"""),
            { Host: "tts.tabbly.io", Path: "/v1/voices" } => FixtureHost.Json("""
                {"voices":[{"voice_id":"Siddhant","kind":"builtin","languages":["en","hi"]},{"voice_id":"My clone","kind":"clone"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.GetAsync("/v1/models", Everlit, Tabbly);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("everlit/speech/669", wire);
        Assert.Contains("everlit/speech/TenantVoice", wire);
        Assert.DoesNotContain("everlit/speech/removed", wire);
        Assert.Contains("tabbly/tabbly-tts-1/Siddhant", wire);
        Assert.Contains("tabbly/tabbly-tts-1/My clone", wire);
        Assert.DoesNotContain("realtime", wire);
        Assert.All(host.Requests.Where(request => request.Host == "tts.tabbly.io"),
            request => Assert.Equal("Bearer " + Tabbly.Item2, request.Headers["Authorization"]));
        using var second = await host.GetAsync("/v1/models", (Everlit.Item1, "api_other_fixture"));
        var other = await GatewayTests.Success(second);
        Assert.Contains("everlit/speech/OtherVoice", other);
        Assert.DoesNotContain("TenantVoice", other);
        Assert.DoesNotContain("tabbly/tabbly-tts-1", other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Everlit_submits_once_and_downloads_audio_without_forwarding_credentials(bool replay)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/speech" => Job(replay ? "succeeded" : "queued", replay ? HttpStatusCode.OK : HttpStatusCode.Accepted),
            "/v1/speech/spch_fixture" => Job("succeeded"),
            "/v1/speech/spch_fixture/audio" => Redirect("https://storage.example.test/narration?sig=private"),
            "/narration?sig=private" => Audio("audio/ogg"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = replay
            ? await host.PostAsync("/v1/audio/speech", """
                {"model":"everlit/speech","input":"[everlit-pause:1] Hello","voice":"TenantVoice","response_format":"opus","bitrate":64,"paragraph_pause":0,"language":"en","speed":1.2,"pronunciations":{"Streaik":"streak"},"metadata":{"note":"kept"}}
                """, Everlit, Idempotency)
            : await host.PostAsync("/api/speech", """
                {"model":"everlit/speech/TenantVoice","text":"[everlit-pause:1] Hello","voice":"ignored","outputFormat":"opus","language":"en","speed":1.2,"providerOptions":{"everlit":{"bitrate":64,"paragraph_pause":0,"pronunciations":{"Streaik":"streak"},"metadata":{"note":"kept"}}}}
                """, Everlit, Idempotency);
        if (replay)
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal("audio/ogg", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
        }
        else
        {
            var wire = await GatewayTests.Success(response);
            Assert.Contains("AQIDBA==", wire);
            Assert.Contains("spch_fixture", wire);
            Assert.Contains("future", wire);
            Assert.DoesNotContain("sig=", wire);
            Assert.DoesNotContain("download_url", wire);
            Assert.DoesNotContain("audio_url", wire);
        }
        var post = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Idempotency.Item2, post.Headers[Idempotency.Item1]);
        Assert.Equal("TenantVoice", (string?)post.Body!["voice"]);
        Assert.Equal("[everlit-pause:1] Hello", (string?)post.Body["text"]);
        Assert.Equal("en", (string?)post.Body["language"]);
        Assert.Equal(0, (int?)post.Body["paragraph_pause"]);
        Assert.Equal(64, (int?)post.Body["bitrate"]);
        Assert.Equal(1.2, (double?)post.Body["speed"]);
        Assert.Equal("opus", (string?)post.Body["format"]);
        Assert.Equal("streak", (string?)post.Body["pronunciations"]!["Streaik"]);
        Assert.Equal("kept", (string?)post.Body["metadata"]!["note"]);
        Assert.Null(post.Body["model"]);
        Assert.Null(post.Body["input"]);
        Assert.Null(post.Body["response_format"]);
        Assert.Equal(replay ? 0 : 1, host.Requests.Count(request => request.Path == "/v1/speech/spch_fixture"));
        Assert.All(host.Requests.Where(request => request.Host == "api.everlit.audio"),
            request => Assert.Equal("Bearer " + Everlit.Item2, request.Headers["Authorization"]));
        var asset = Assert.Single(host.Requests, request => request.Host == "storage.example.test");
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.False(asset.Headers.ContainsKey(Idempotency.Item1));
    }

    [Theory]
    [InlineData("failed", HttpStatusCode.BadGateway)]
    [InlineData("expired", HttpStatusCode.Gone)]
    [InlineData("succeeded", HttpStatusCode.BadGateway)]
    public async Task Everlit_stops_at_terminal_failure_or_unsafe_redirect(string status, HttpStatusCode expected)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/speech" => Job(status),
            "/v1/speech/spch_fixture/audio" => Redirect("http://localhost/private"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var result = await host.PostAsync("/api/speech", """{"model":"everlit/speech/669","text":"hello"}""", Everlit);
        Assert.Equal(expected, result.StatusCode);
        var error = await result.Content.ReadAsStringAsync();
        if (status == "failed") Assert.Contains("No speakable content", error);
        Assert.DoesNotContain(Everlit.Item2, error);
        Assert.All(host.Requests, request => Assert.Equal("api.everlit.audio", request.Host));
        Assert.Equal(status == "succeeded" ? 2 : 1, host.Requests.Count);
    }

    [Fact]
    public async Task Everlit_polling_honors_request_cancellation()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/speech") return Job("queued", HttpStatusCode.Accepted);
            Assert.Equal("/v1/speech/spch_fixture", request.Path);
            polled.TrySetResult();
            var response = Job("processing");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            return response;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var call = new HttpRequestMessage(HttpMethod.Post, "/api/speech")
        { Content = new StringContent("""{"model":"everlit/speech/669","text":"hello"}""", System.Text.Encoding.UTF8, "application/json") };
        call.Headers.Add(Everlit.Item1, Everlit.Item2);
        var pending = host.Client.SendAsync(call, stop.Token);
        await polled.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("wav", "audio/wav")]
    [InlineData("pcm", "audio/pcm")]
    [InlineData("mp3", "audio/mpeg")]
    [InlineData("opus", "audio/ogg")]
    [InlineData("flac", "audio/flac")]
    public async Task Tabbly_passes_native_audio_file_options_and_returns_identical_audio(string format, string mime)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("tts.tabbly.io", request.Host);
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("Bearer " + Tabbly.Item2, request.Headers["Authorization"]);
            Assert.Equal("[whispers] Hello", (string?)request.Body!["input"]);
            Assert.Equal("My clone", (string?)request.Body["voice"]);
            Assert.Equal("hi", (string?)request.Body["language"]);
            Assert.Equal(format, (string?)request.Body["response_format"]);
            Assert.Equal(0, (int?)request.Body["seed"]);
            Assert.Equal(0.8, (double?)request.Body["temperature"]);
            Assert.Equal(32, (int?)request.Body["top_k"]);
            Assert.Equal(1.1, (double?)request.Body["repetition_penalty"]);
            Assert.False((bool?)request.Body["normalize"]);
            Assert.False((bool?)request.Body["stream"]);
            Assert.Null(request.Body["model"]);
            return Audio(mime);
        });
        using var native = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"tabbly/tabbly-tts-1/My clone","input":"[whispers] Hello","language":"hi","response_format":"{{format}}","seed":0,"temperature":0.8,"top_k":32,"repetition_penalty":1.1,"normalize":false}
            """, Tabbly);
        native.EnsureSuccessStatusCode();
        Assert.Equal(mime, native.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await native.Content.ReadAsByteArrayAsync());
        using var sdk = await host.PostAsync("/api/speech", $$"""
            {"model":"tabbly/tabbly-tts-1","voice":"My clone","text":"[whispers] Hello","language":"hi","outputFormat":"{{format}}","providerOptions":{"tabbly":{"seed":0,"temperature":0.8,"top_k":32,"repetition_penalty":1.1,"normalize":false} } }
            """, Tabbly);
        var result = JsonNode.Parse(await GatewayTests.Success(sdk))!;
        Assert.Equal("AQIDBA==", (string?)result["audio"]!["base64"]);
        Assert.Equal(format, (string?)result["audio"]!["format"]);
        Assert.Equal(mime, (string?)result["audio"]!["mediaType"]);
    }

    [Theory]
    [InlineData("/v1/audio/speech", """{"model":"tabbly/tabbly-tts-1","input":"hello","language":"en","stream":true}""")]
    [InlineData("/v1/audio/speech", """{"model":"tabbly/tabbly-tts-1","input":"hello","language":"en","stream_format":"sse"}""")]
    [InlineData("/api/speech", """{"model":"tabbly/tabbly-tts-1","text":"hello"}""")]
    [InlineData("/api/speech/stream", """{"model":"tabbly/tabbly-tts-1","text":[{"type":"text","text":"hello"}],"language":"en","providerOptions":{"tabbly":{"stream":true}}}""")]
    public async Task Tabbly_rejects_streaming_and_missing_language_before_synthesis(string route, string payload)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Synthesis must not be submitted."));
        using var result = await host.PostAsync(route, payload, Tabbly);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Gateway_frames_Tabbly_file_audio_without_using_upstream_streaming()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("hello", (string?)request.Body!["input"]);
            Assert.Equal("hi", (string?)request.Body["language"]);
            Assert.Equal("pcm", (string?)request.Body["response_format"]);
            Assert.False((bool?)request.Body["stream"]);
            return Audio("audio/pcm");
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"tabbly/tabbly-tts-1/My clone","text":[{"type":"text","text":"hel"},{"type":"text","text":"lo"}],"outputFormat":{"type":"pcm"},"providerOptions":{"tabbly":{"language":"hi"}}}
            """, Tabbly);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("AQIDBA==", wire);
        Assert.Contains("\"rate\":24000", wire);
        Assert.Contains("\"type\":\"finish\"", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Tabbly_chat_returns_a_provider_executed_audio_result()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("en", (string?)request.Body!["language"]);
            Assert.Equal("My clone", (string?)request.Body["voice"]);
            Assert.Equal("wav", (string?)request.Body["response_format"]);
            return Audio("audio/wav");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"tabbly/tabbly-tts-1/My clone","messages":[{"role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"tabbly":{"language":"en"}}}
            """, Tabbly);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Contains("\"mimeType\":\"audio/wav\"", wire);
        Assert.Contains("AQIDBA==", wire);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddEverlit().AddTabbly(), additionalHttpClients: ["everlit", "everlit-assets", "tabbly"]);

    private static HttpResponseMessage Job(string status, HttpStatusCode code = HttpStatusCode.OK)
    {
        var response = FixtureHost.Json($$"""
            {"id":"spch_fixture","status":"{{status}}","format":"opus","audio_url":"https://ignored.example/unsafe","download_url":"https://ignored.example/download?sig=private","usage":{"characters":5},"future":{"preserved":true},"error":{"message":"No speakable content"} }
            """);
        response.StatusCode = code;
        return response;
    }

    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Found) { Headers = { Location = new(url) } };
    private static HttpResponseMessage Audio(string mime) => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new(mime) } } };
}
