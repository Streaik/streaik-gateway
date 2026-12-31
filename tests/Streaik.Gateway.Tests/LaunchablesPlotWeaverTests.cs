using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LaunchablesPlotWeaverTests
{
    private static readonly (string, string) Launch = ("X-launchables-Key", "launch_fixture");
    private static readonly (string, string) Plot = ("X-plotweaver-Key", "pw_prod_fixture");
    private const string Token = "/api/realtime/token/plotweaver/storm-asr-2.0";

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(call =>
        {
            if (call.Host == "api.plotweaver.app")
            {
                Assert.Equal(Plot.Item2, call.Headers["X-API-Key"]);
                Assert.False(call.Headers.ContainsKey("Authorization"));
            }
            else Assert.Equal("api.launchables.ai", call.Host);
            return respond(call);
        }, services => services.AddLaunchables().AddPlotWeaver(), additionalHttpClients: ["launchables", "plotweaver"]);

    [Fact]
    public async Task Discovery_filters_retired_models_and_clones_and_never_publishes_signed_links()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.False(call.Headers.ContainsKey("Authorization"));
            return call.Path switch
            {
                "/v1/models" => FixtureHost.Json("""{"models":[{"id":"myles-g-31b"},{"id":"myles-g-old"},{"id":"myles-g-31b"},{"id":"myles-150m"}],"retired":["myles-g-old"]}"""),
                "/v1/voices?type=builtin" => FixtureHost.Json("""[{"voice_id":"chinwe","name":"Chinwe","type":"builtin","sample_url":"https://samples.test/?signed"},{"voice_id":"private","type":"cloned"}]"""),
                _ => throw new InvalidOperationException(call.Path)
            };
        });
        using var response = await host.GetAsync("/v1/models", Launch, Plot);
        var wire = await GatewayTests.Success(response);
        var models = JsonNode.Parse(wire)!["data"]!.AsArray();
        Assert.Single(models, m => (string?)m!["type"] == "decision" && (string?)m["id"] == "launchables/myles-g-31b");
        Assert.Contains("plotweaver/speech/chinwe", wire);
        Assert.Contains("plotweaver/storm-mt-2.0", wire);
        Assert.DoesNotContain("signed", wire);
        Assert.DoesNotContain("private", wire);
        Assert.DoesNotContain("myles-g-old", wire);
        Assert.DoesNotContain("myles-150m", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/decisions", "/v1/decide")]
    [InlineData("/v1/decisions", "/v1/systemone")]
    public async Task Launchables_keeps_references_answers_and_usage_without_shared_price(string route, string path)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(path, call.Path);
            Assert.Equal("Bearer " + Launch.Item2, call.Headers["Authorization"]);
            var body = call.Body!;
            Assert.Equal("myles-g-12b", (string?)body["model"]);
            Assert.Equal(140, (int?)body["image_budget"]);
            Assert.Null(body["systemone"]);
            var reference = route == "/api/decisions" ? "Receipt" : "image_0";
            Assert.Contains(reference, body["state"]!.ToJsonString());
            Assert.Equal("AQID", (string?)body["assets"]![reference]!["data_base64"]);
            Assert.Equal("noul", (string?)body["questions"]!["matches"]!["type"]);
            return FixtureHost.Json("""{"model":"myles-g-12b","truncated":true,"state_chars":{"original":9,"kept":8},"answers":{"matches":{"type":"noul","noul":0.91}},"usage":{"input_tokens":50,"output_tokens":1}}""");
        });
        using var response = await host.PostAsync(route, route == "/api/decisions" ? """
            {"model":"launchables/myles-g-12b","state":[{"type":"json","value":{"receipt":"Receipt"}}],
             "questions":{"matches":{"type":"boolean","instructions":"Paid?"}},
             "providerOptions":{"launchables":{"image_budget":140,"assets":{"Receipt":{"type":"image","format":"jpeg","data_base64":"AQID"}}}}}
            """ : """
            {"model":"launchables/myles-g-12b","systemone":true,"image_budget":140,
             "input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "questions":[{"name":"matches","type":"predicate","instructions":"Paid?"}]}
            """, Launch);
        var metadata = JsonNode.Parse(await GatewayTests.Success(response))!["providerMetadata"]!;
        Assert.Equal(50, (int?)metadata["launchables"]!["usage"]!["input_tokens"]);
        Assert.Equal(8, (int?)metadata["launchables"]!["state_chars"]!["kept"]);
        Assert.Null(metadata["gateway"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("{\"image_budget\":50}")]
    [InlineData("{\"images\":[\"https://example.test/receipt.png\"]}")]
    [InlineData("{\"images\":[1,2,3,4,5,6,7,8,9]}")]
    public async Task Invalid_images_never_leave_the_gateway(string options)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"launchables/myles-g-12b","input":"test","questions":[{"type":"predicate","instructions":"Paid?"}],
            """ + options[1..], Launch);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlotWeaver_speech_selects_the_right_transport_and_keeps_native_headers(bool stream)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(stream ? "/v1/speech/stream" : "/v1/speech", call.Path);
            Assert.Equal("chinwe", (string?)call.Body!["voice_id"]);
            Assert.Null(call.Body["model"]);
            Assert.Equal("ig", (string?)call.Body["language"]);
            Assert.False((bool?)call.Body["normalize"]);
            // One second, 24 kHz mono signed PCM16.
            var wave = new byte[48044];
            Convert.FromHexString("52494646A4BB000057415645666D74201000000001000100C05D000080BB0000020010006461746180BB0000").CopyTo(wave, 0);
            var content = new ByteArrayContent(stream ? [1, 2, 3, 4] : wave);
            content.Headers.ContentType = new(stream ? "audio/pcm" : "audio/wav");
            var audio = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            audio.Headers.Add("X-Characters", "19");
            audio.Headers.Add("X-Model", "storm-gust");
            return audio;
        });
        using var result = await host.PostAsync(stream ? "/api/speech/stream" : "/api/speech", JsonSerializer.Serialize(new
        {
            model = "plotweaver/speech/chinwe", text = stream ? (object)new[] { new { text = "Hello" } } : "Hello",
            providerOptions = new { plotweaver = new { language = "ig", normalize = false } }
        }), Plot);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("X-Characters", wire, StringComparison.OrdinalIgnoreCase);
        if (stream) { Assert.Contains("AQIDBA==", wire); Assert.Contains("24000", wire); Assert.Contains("\"characters\":19", wire); }
        else Assert.Contains("0.001", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task PlotWeaver_batch_and_translation_preserve_native_metadata_and_duration_meter()
    {
        await using var host = await Start(call =>
        {
            if (call.Path == "/v1/transcriptions")
            {
                Assert.Contains("Augmentin", call.RawBody);
                Assert.DoesNotContain("storm-asr", call.RawBody);
                return FixtureHost.Json("""{"text":"Hello","detected_language":"yo","languages_detected":["yo","en"],"audio_duration_s":3.2,"model":"storm-asr-2.0","segments":[{"start":0,"end":2,"text":"Hello"}]}""");
            }
            Assert.Equal("/v1/translations", call.Path);
            Assert.Equal("Hello", (string?)call.Body!["text"]);
            Assert.Equal("yo", (string?)call.Body["target_language"]);
            Assert.Null(call.Body["model"]);
            return FixtureHost.Json("""{"translated_text":"Bawo","pivoted":true,"pivot_intermediate_text":"intermediate","model":"storm-mt-2.0"}""");
        });
        using var recording = await host.PostAsync("/api/transcriptions", """
            {"model":"plotweaver/storm-asr-2.0","audio":"AQIDBA==","mediaType":"audio/wav","providerOptions":{"plotweaver":{"keyterms":["Augmentin"],"timestamps":"segment"}}}
            """, Plot);
        var transcript = JsonNode.Parse(await GatewayTests.Success(recording))!;
        Assert.Equal("yo", (string?)transcript["language"]);
        Assert.Equal(2, (int?)transcript["segments"]![0]!["endSecond"]);
        Assert.Equal(0.00016m, (decimal?)transcript["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Contains("languages_detected", transcript.ToJsonString());
        using var translation = await host.PostAsync("/api/chat", """
            {"model":"plotweaver/storm-mt-2.0","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"plotweaver":{"source_language":"en","target_language":"yo"}}}
            """, Plot);
        var wire = await GatewayTests.Success(translation);
        Assert.Contains("Bawo", wire);
        Assert.Contains("pivot_intermediate_text", wire);
        Assert.Contains("0.00045", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("srt")]
    [InlineData("vtt")]
    public async Task PlotWeaver_beta_uses_language_not_model_and_returns_native_subtitles(string format)
    {
        const string subtitle = "1\n00:00:00.000 --> 00:00:02.000\nHabari\n";
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/transcriptions", call.Path);
            Assert.Contains("sw", call.RawBody);
            Assert.Contains(format, call.RawBody);
            Assert.DoesNotContain("storm-asr", call.RawBody);
            return new(HttpStatusCode.OK) { Content = new StringContent(subtitle) };
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("plotweaver/storm-asr-3.0"), "model");
        form.Add(new StringContent("sw"), "language");
        form.Add(new StringContent(format), "response_format");
        form.Add(new ByteArrayContent([1, 2]) { Headers = { ContentType = new("audio/wav") } }, "file", "speech.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Plot);
        Assert.Equal(subtitle, await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broker_never_returns_a_permanent_or_broad_token(bool broad)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/tokens", call.Path);
            Assert.Equal("[\"transcription\"]", call.Body!["scopes"]!.ToJsonString());
            Assert.Equal(60, (int?)call.Body["ttl_seconds"]);
            return FixtureHost.Json(JsonSerializer.Serialize(new { token = "pw_tmp_abc.def", expires_in = 60, expires_at = DateTimeOffset.UtcNow.AddSeconds(60),
                scopes = broad ? new[] { "speech", "transcription" } : new[] { "transcription" } }));
        });
        using var result = await host.PostAsync(Token, "{}", Plot);
        var wire = await result.Content.ReadAsStringAsync();
        Assert.Equal(!broad, result.IsSuccessStatusCode);
        Assert.DoesNotContain(Plot.Item2, wire);
        Assert.Equal(!broad, wire.Contains("pw_tmp_abc.def"));
        using var beta = await host.PostAsync(Token.Replace("2.0", "3.0"), "{}", Plot);
        Assert.False(beta.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }
}
