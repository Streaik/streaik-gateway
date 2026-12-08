using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class GoogleSpeechTests
{
    private const string Model = "google/gemini-3.8-flash-tts";
    private static readonly (string, string) Key = ("X-Google-Key", "google-speech-fixture");
    private const string Transcript = """
        [{"type":"user_input","content":[
          {"type":"text","text":"  Welcome <short pause> Jane!  ","annotations":[{"type":"speech_metadata","speaker":"Joe","style":"cheerful"}]},
          {"type":"text","text":"Hello Joe!","annotations":[{"type":"speech_metadata","speaker":"Jane"}]}]}]
        """;
    private const string Generation = """{"speech_config":{"speakers":[{"speaker":"Joe","voice":"Puck"},{"speaker":"Jane","voice":"Kore"}]}}""";
    private const string Wave = "UklGRigAAABXQVZFZm10IBAAAAABAAEAwF0AAIC7AAACABAAZGF0YQQAAAABAgME";

    [Theory]
    [InlineData("/api/speech", true)]
    [InlineData("/api/speech", false)]
    [InlineData("/api/speech/stream", false)]
    [InlineData("/v1/audio/speech", true)]
    [InlineData("/v1/audio/speech", false)]
    public async Task Passes_native_turns_through_without_instruction_prefix_or_storage(string path, bool array)
    {
        var generation = JsonNode.Parse(Generation);
        var body = new JsonObject { ["model"] = Model, ["instructions"] = "Do not insert this into verbatim dialogue." };
        var input = array ? JsonNode.Parse(Transcript) : JsonValue.Create(Transcript);
        if (path == "/v1/audio/speech")
        {
            body["input"] = input;
            body["generation_config"] = generation;
            body["store"] = true;
            body["response_format"] = "wav";
        }
        else
        {
            body["text"] = path.EndsWith("/stream", StringComparison.Ordinal)
                ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = input }) : input;
            body["providerOptions"] = new JsonObject { ["google"] = new JsonObject { ["generation_config"] = generation, ["store"] = true } };
        }

        await using var host = await FixtureHost.StartAsync(_ => Audio(Wave, "audio/wav"), liveProviders: true);
        using var response = await host.PostAsync(path, body.ToJsonString(), Key);
        if (path == "/v1/audio/speech")
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(Convert.FromBase64String(Wave), await response.Content.ReadAsByteArrayAsync());
        }
        else Assert.Contains(Wave, await GatewayTests.Success(response));

        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1beta/interactions", request.Path);
        Assert.Equal(Key.Item2, request.Headers["x-goog-api-key"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Transcript), request.Body!["input"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Generation), request.Body!["generation_config"]));
        Assert.False((bool)request.Body!["store"]!);
        Assert.Equal("audio", (string?)request.Body!["response_format"]!["type"]);
    }

    [Fact]
    public async Task Leaves_unrelated_json_as_text_and_requests_pcm_explicitly_on_3_8()
    {
        await using var host = await FixtureHost.StartAsync(_ => Audio("AQIDBA==", "audio/l16;rate=24000"), liveProviders: true);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"google/gemini-3.8-flash-tts","text":"[1,2,3]","instructions":"Read it.","voice":"Puck","outputFormat":"pcm"}
            """, Key);
        var audio = JsonNode.Parse(await GatewayTests.Success(response))!["audio"]!;
        Assert.Equal("pcm", (string?)audio["format"]);
        Assert.Equal("AQIDBA==", (string?)audio["base64"]);
        var request = Assert.Single(host.Requests).Body!;
        Assert.Equal("Read it.\n\n[1,2,3]", (string?)request["input"]);
        Assert.Equal("Puck", (string?)request["generation_config"]!["speech_config"]![0]!["voice"]);
        Assert.Equal("audio/l16", (string?)request["response_format"]!["mime_type"]);
    }

    [Fact]
    public async Task Wraps_preview_pcm_once_for_wav_requests()
    {
        await using var host = await FixtureHost.StartAsync(_ => Audio("AQIDBA==", "audio/L16;rate=24000"), liveProviders: true);
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"google/gemini-3.1-flash-tts-preview","input":"Hello","response_format":"wav"}
            """, Key);
        response.EnsureSuccessStatusCode();
        Assert.Equal(Convert.FromBase64String(Wave), await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("/api/speech", "text")]
    [InlineData("/v1/audio/speech", "input")]
    public async Task Rejects_non_google_arrays_and_non_text_google_input(string path, string field)
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Must not contact upstream."), liveProviders: true);
        using var other = await host.PostAsync(path, $$"""{"model":"openai/tts-1","{{field}}":{{Transcript}}}""", ("X-OpenAI-Key", "openai-speech-fixture"));
        using var google = await host.PostAsync(path, $$"""{"model":"{{Model}}","{{field}}":[{"type":"audio","uri":"https://example.test/audio.wav"}]}""", Key);
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, google.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static HttpResponseMessage Audio(string data, string mime) => FixtureHost.Json($$"""
        {"steps":[{"type":"model_output","content":[{"type":"audio","mime_type":"{{mime}}","data":"{{data}}"}]}]}
        """);
}
