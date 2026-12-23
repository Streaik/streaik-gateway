using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class BotnoiTests
{
    private static readonly (string, string) Key = ("X-Botnoi-Key", "botnoi-fixture-key");
    private const string Thai = "สวัสดีค่ะ [laughter] delay{0.5} |สวัสดี|";
    private const string Srt = "1\n00:00:00,000 --> 00:00:01,000\nHello\n";

    [Fact]
    public async Task Discovery_keeps_versions_and_private_clones_separate()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/openapi/v1/get_speaker_data" => FixtureHost.Json("""[{"speaker_id":"8","eng_name":"Classic"}]"""),
            "/openapi/v1/get_speaker_data_v2" => FixtureHost.Json("""[{"speaker_id":"8","eng_name":"Premium"}]"""),
            "/openapi/v1/get_speaker_data_v4" => FixtureHost.Json("""{"data":{"data":[{"id":"8","voice_id":"8","display_name":"Expressive"}]}}"""),
            "/openapi/v1/get_clone_voices" => request.Headers["botnoi-token"] == Key.Item2
                ? FixtureHost.Json("""{"data":[{"speaker_id":"private_voice","name":"Private","own":true}]}""") : FixtureHost.Json("""{"data":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("botnoi/", await GatewayTests.Success(anonymous));
        using var first = await host.GetAsync("/v1/models", Key);
        var catalog = await GatewayTests.Success(first);
        foreach (var model in new[] { "v1/8", "v2/8", "v4/8", "v4d", "clone/private_voice", "gensub" })
            Assert.Contains($"botnoi/{model}", catalog);
        using var other = await host.GetAsync("/v1/models", (Key.Item1, "another-fixture-key"));
        Assert.DoesNotContain("private_voice", await GatewayTests.Success(other));
    }

    [Theory]
    [InlineData("v1/1", "generate_audio", "1", false)]
    [InlineData("v2/8", "generate_audio_v2", "8", false)]
    [InlineData("v4/2", "generate_audio_v4", "2", true)]
    [InlineData("v4d", "generate_audio_v4d", null, true)]
    [InlineData("clone/my_clone", "generate_audio_clone", "my_clone", true)]
    public async Task Speech_preserves_native_text_and_fields(string model, string endpoint, string? speaker, bool direct)
    {
        const string signed = "https://cdn.example.com/speech.wav?token=short-lived";
        await using var host = await Start(request =>
        {
            if (request.Path == "/speech.wav?token=short-lived")
            {
                Assert.False(request.Headers.ContainsKey("botnoi-token"));
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Wav();
            }
            Assert.Equal("/openapi/v1/" + endpoint, request.Path);
            Assert.Equal(Key.Item2, request.Headers["botnoi-token"]);
            Assert.Equal(speaker, (string?)request.Body?["speaker"]);
            Assert.Equal(Thai, (string?)request.Body?["text"]);
            Assert.Equal("wav", (string?)request.Body?["type_media"]);
            Assert.Equal(direct ? "false" : "True", (string?)request.Body?["save_file"]);
            if (model.StartsWith("v4/"))
            {
                Assert.Equal(100, (int?)request.Body?["volume"]);
                Assert.True((bool?)request.Body?["trim_breath"]);
            }
            if (model == "v4d") Assert.Equal("whisper", (string?)request.Body?["style"]);
            return direct ? Wav() : FixtureHost.Json($$"""{"audio_url":"{{signed}}","point":456,"user_monthly_point":12}""");
        });
        var options = new JsonObject { ["type_media"] = "wav" };
        if (direct) options["save_file"] = "false";
        if (model.StartsWith("v4/")) { options["volume"] = 100; options["trim_breath"] = true; }
        if (model == "v4d") options["style"] = "whisper";
        var body = new JsonObject { ["model"] = "botnoi/" + model, ["text"] = Thai, ["providerOptions"] = new JsonObject { ["botnoi"] = options } };
        using var result = await host.PostAsync("/api/speech", body.ToJsonString(), Key);
        var speech = await GatewayTests.Success(result);
        Assert.Contains("audio/wav", speech);
        Assert.DoesNotContain("short-lived", speech);
        if (!direct) Assert.Contains("456", speech);
    }

    [Fact]
    public async Task Upload_and_url_transcription_preserve_native_fields_and_subtitle_output()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Key.Item2, request.Headers["botnoi-token"]);
            if (request.Path == "/api/genai/gensub_json")
            {
                Assert.Equal("https://example.com/audio.wav", (string?)request.Body?["audio_url"]);
                Assert.Equal("en", (string?)request.Body?["language"]);
                return FixtureHost.Json("""{"data":{"transcription":"Hello","current_point":12},"message":"Transcribe successfully"}""");
            }
            Assert.Equal("/api/genai/gensub_upload", request.Path);
            Assert.Contains("name=audio_file", request.RawBody);
            Assert.Contains("name=max_duration", request.RawBody);
            Assert.Contains("name=max_silence", request.RawBody);
            Assert.Contains("name=srt", request.RawBody);
            Assert.Contains("yes", request.RawBody);
            return new() { Content = new StringContent(Srt, Encoding.UTF8, "application/x-subrip") };
        });
        using var url = await host.PostAsync("/api/transcriptions", """
            {"model":"botnoi/gensub","audio":"https://example.com/audio.wav","providerOptions":{"botnoi":{"language":"en"}}}
            """, Key);
        Assert.Contains("current_point", await GatewayTests.Success(url));
        using var json = await host.PostAsync("/v1/audio/transcriptions", """{"model":"botnoi/gensub","audio_url":"https://example.com/audio.wav","language":"en"}""", Key);
        Assert.Contains("Hello", await GatewayTests.Success(json));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("botnoi/gensub"), "model");
        form.Add(new StringContent("srt"), "response_format");
        form.Add(new StringContent("7"), "max_duration");
        form.Add(new StringContent("0.25"), "max_silence");
        form.Add(new ByteArrayContent("RIFFtestWAVE"u8.ToArray()) { Headers = { ContentType = new("audio/wav") } }, "file", "voice.wav");
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = form };
        upload.Headers.Add(Key.Item1, Key.Item2);
        using var transcript = await host.Client.SendAsync(upload);
        Assert.Equal(Srt, await GatewayTests.Success(transcript));
        Assert.Equal("application/x-subrip", transcript.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task Synthesis_returns_retry_after_without_retrying_or_leaking_credentials(int status)
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json($$"""{"detail":"Try later {{Key.Item2}}"}""", (HttpStatusCode)status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        });
        using var result = await host.PostAsync("/v1/audio/speech", """{"model":"botnoi/v4/2","input":"Hello"}""", Key);
        Assert.Equal((HttpStatusCode)status, result.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), result.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain(Key.Item2, await result.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage Wav() => new() { Content = new ByteArrayContent("RIFFtestWAVE"u8.ToArray()) { Headers = { ContentType = new("audio/wav") } } };
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddBotnoi(), additionalHttpClients: ["botnoi", "botnoi-assets"]);
}
