using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class HicapMixlayerVogentTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Audio = "/v1/audio/speech", Speech = "/api/speech";
    private const string Future = """{"nested":[null,0,false,{"empty":[]}]}""";
    private static readonly (string, string) Hicap = ("X-Hicap-Key", "hicap-fixture"), Mixlayer = ("X-Mixlayer-Key", "mixlayer-fixture"),
        Vogent = ("X-Vogent-Key", "vogent-fixture");

    [Fact]
    public async Task Discovery_preserves_native_ids_and_uses_provider_specific_auth()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.hicap.ai" or "mixlayer.ai", "/v1/models") => FixtureHost.Reply(request),
            ("api.vogent.ai", "/api/voices") => FixtureHost.Json("""{"voices":[{"id":"Voice-A","name":"Ava","description":"One"}],"cursor":"next / page"}"""),
            ("api.vogent.ai", "/api/voices?cursor=next%20%2F%20page") => FixtureHost.Json("""{"voices":[{"id":"voice-a"},{"id":"voice-b"}],"cursor":null}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, allowKeylessHicapListing: true);
        using var anonymous = await host.GetAsync("/v1/models");
        var visible = await GatewayTests.Success(anonymous);
        Assert.Contains("hicap/vendor/Model", visible);
        Assert.DoesNotContain("mixlayer/", visible);
        Assert.DoesNotContain("vogent/", visible);
        Assert.Equal("api.hicap.ai", Assert.Single(host.Requests).Host);

        using var authorized = await host.GetAsync("/v1/models", Hicap, Mixlayer, Vogent);
        var models = (await Body(authorized))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("language", (string?)models["hicap/vendor/Model"]!["type"]);
        Assert.Equal("language", (string?)models["mixlayer/vendor/Model"]!["type"]);
        foreach (var model in new[] { "tts", "tts/multispeaker", "tts/Voice-A", "tts/voice-b" })
            Assert.Equal("speech", (string?)models[$"vogent/{model}"]!["type"]);
        Assert.Equal("One", (string?)models["vogent/tts/Voice-A"]!["description"]);
        Assert.DoesNotContain("vogent/tts/voice-a", models.Keys);
        Assert.All(host.Requests.Where(request => request.Host == "api.hicap.ai"), request =>
        {
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False(request.Headers.ContainsKey("api-key"));
        });
        Assert.Equal("Bearer " + Mixlayer.Item2, Assert.Single(host.Requests, request => request.Host == "mixlayer.ai").Headers["Authorization"]);
        var voices = host.Requests.Where(request => request.Host == "api.vogent.ai").ToArray();
        Assert.Equal(2, voices.Length);
        Assert.All(voices, request => Assert.Equal("Bearer " + Vogent.Item2, request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("hicap", Chat, Chat, false)]
    [InlineData("hicap", Chat, Chat, true)]
    [InlineData("hicap", Responses, Responses, false)]
    [InlineData("hicap", Responses, Responses, true)]
    [InlineData("hicap", Messages, Chat, false)]
    [InlineData("hicap", Vercel, Chat, true)]
    [InlineData("mixlayer", Chat, Chat, false)]
    [InlineData("mixlayer", Chat, Chat, true)]
    [InlineData("mixlayer", Responses, Responses, false)]
    [InlineData("mixlayer", Responses, Responses, true)]
    [InlineData("mixlayer", Messages, Responses, true)]
    [InlineData("mixlayer", Vercel, Responses, true)]
    public async Task Text_routes_keep_native_metadata_and_do_not_override_routing(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var request = Turn(route);
        request["model"] = $"{provider}/vendor/Model";
        if (route != Vercel) request["stream"] = stream;
        var options = new JsonObject { ["future"] = JsonNode.Parse(Future), ["model"] = "wrong", ["stream"] = !stream,
            ["api-key"] = "wrong", ["authorization"] = "wrong" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else if (route == upstream) request["providerOptions"] = new JsonObject { [provider] = options };
        else request[provider] = options;

        using var response = await host.PostAsync(route, request.ToJsonString(), provider == "hicap" ? Hicap : Mixlayer);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        var call = Assert.Single(host.Requests);
        Assert.Equal(upstream, call.Path);
        Assert.Equal(stream, call.Stream);
        Assert.Equal("vendor/Model", (string?)call.Body!["model"]);
        Assert.Equal(stream, (bool?)call.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), call.Body["future"]));
        foreach (var name in new[] { provider, "providerOptions", "api-key", "authorization" }) Assert.Null(call.Body[name]);
        if (provider == "hicap")
        {
            Assert.Equal("api.hicap.ai", call.Host);
            Assert.Equal(Hicap.Item2, call.Headers["api-key"]);
            Assert.False(call.Headers.ContainsKey("Authorization"));
        }
        else
        {
            Assert.Equal("mixlayer.ai", call.Host);
            Assert.Equal("Bearer " + Mixlayer.Item2, call.Headers["Authorization"]);
        }
    }

    [Fact]
    public async Task Vogent_single_voice_and_formats_preserve_native_options_and_safe_response_metadata()
    {
        await using var host = await Start(_ => Binary());
        using var response = await host.PostAsync(Speech, """
            {"model":"vogent/tts/Voice-A","text":"say this","voice":"wrong","outputFormat":"pcm","speed":1.1,
             "providerOptions":{"vogent":{"voiceId":"also-wrong","sampleRate":16000,"format":{"outputType":"MP3","future":[null,false]},
               "voiceOptionValues":[{"optionId":"pace","value":"calm","extra":[0,null]}],"authorization":"wrong","text":"spoof"}}}
            """, Vogent);
        var result = await Body(response);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("audio/pcm", (string?)result["audio"]!["mediaType"]);
        var raw = result["providerMetadata"]!["vogent"]!["headers"]!.AsObject();
        Assert.Contains(raw, header => header.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase) && (string?)header.Value == "vogent-trace");
        Assert.DoesNotContain(raw, header => header.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result["warnings"]!.AsArray(), warning => (string?)warning?["feature"] == "speed");

        var call = Assert.Single(host.Requests);
        Assert.Equal(("api.vogent.ai", "/api/tts"), (call.Host, call.Path));
        Assert.Equal("Bearer " + Vogent.Item2, call.Headers["Authorization"]);
        Assert.Equal("audio/pcm", call.Headers["Accept"]);
        Assert.Equal("Voice-A", (string?)call.Body!["voiceId"]);
        Assert.Equal("say this", (string?)call.Body["text"]);
        Assert.Equal("RAW_PCM16", (string?)call.Body["format"]!["outputType"]);
        Assert.Equal(16000, (int?)call.Body["format"]!["sampleRate"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,false]"), call.Body["format"]!["future"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[0,null]"), call.Body["voiceOptionValues"]![0]!["extra"]));
        Assert.Null(call.Body["authorization"]);
    }

    [Fact]
    public async Task Vogent_streams_native_binary_and_supports_the_single_line_shorthand()
    {
        await using var host = await Start(_ => Binary());
        using var response = await host.PostAsync(Audio, """
            {"model":"vogent/tts/multispeaker","input":"narrate","voice":"Reader","stream_format":"sse","response_format":"mp3"}
            """, Vogent);
        var frames = GatewayTests.StreamParts(await GatewayTests.Success(response)).ToArray();
        Assert.Equal("speech.audio.done", (string?)frames.Last()["type"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, frames.Where(frame => (string?)frame["type"] == "speech.audio.delta")
            .SelectMany(frame => Convert.FromBase64String((string)frame["audio"]!)).ToArray());
        var call = Assert.Single(host.Requests);
        Assert.Equal("/api/tts/multispeaker", call.Path);
        Assert.Equal("audio/mpeg", call.Headers["Accept"]);
        Assert.Equal("Reader", (string?)call.Body!["lines"]![0]!["voiceId"]);
        Assert.Equal("narrate", (string?)call.Body["lines"]![0]!["text"]);
        Assert.Null(call.Body["stream_format"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Vogent_chat_routes_forward_multispeaker_lines_without_normalizing_unknown_fields(string route)
    {
        await using var host = await Start(_ => Binary());
        var request = Turn(route);
        request["model"] = "vogent/tts/multispeaker";
        var lines = JsonNode.Parse("""[{"text":"first","voiceId":"a","future":{"pause":[null,0]}},{"text":"second","voiceId":"b"}]""");
        var options = new JsonObject { ["lines"] = lines!.DeepClone(), ["format"] = new JsonObject { ["outputType"] = "WAV_PCM16", ["sampleRate"] = 22050 } };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["vogent"] = options };
        else request["vogent"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Vogent);
        var result = await GatewayTests.Success(response);
        Assert.Contains("AQID", result);
        Assert.Contains("vogent-trace", result);
        var call = Assert.Single(host.Requests);
        Assert.Equal("/api/tts/multispeaker", call.Path);
        Assert.True(JsonNode.DeepEquals(lines, call.Body!["lines"]));
        Assert.Equal(22050, (int?)call.Body["format"]!["sampleRate"]);
    }

    [Fact]
    public async Task Vogent_rejects_malformed_multispeaker_lines_before_sending()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request."));
        using var response = await host.PostAsync(Audio, """
            {"model":"vogent/tts/multispeaker","input":"narrate","vogent":{"lines":[{"text":"voice missing"}]}}
            """, Vogent);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static JsonObject Turn(string route) => JsonNode.Parse(route switch
    {
        Responses => """{"input":"Hi"}""",
        Messages => """{"max_tokens":16,"messages":[{"role":"user","content":"Hi"}]}""",
        Vercel => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""",
        _ => """{"messages":[{"role":"user","content":"Hi"}]}"""
    })!.AsObject();

    private static HttpResponseMessage Binary()
    {
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        result.Headers.Add("X-Request-Id", "vogent-trace");
        result.Headers.TryAddWithoutValidation("Set-Cookie", "private=1");
        return result;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool allowKeylessHicapListing = false)
        => FixtureHost.StartAsync(reply, services => services.AddHicap().AddMixlayer().AddVogent(),
            configureHost: host => host.Configuration["Providers:hicap:AllowKeylessModelListing"] = allowKeylessHicapListing.ToString(),
            additionalHttpClients: ["hicap", "mixlayer", "vogent"]);
}
