using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class GoogleMediaDiscoveryTests
{
    private const string Robotics = "gemini-robotics-er-2-streaming-preview";
    private static readonly (string, string) Key = ("X-Google-Key", "google-media-fixture");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_and_fallback_advertise_exact_model_capabilities(bool fallback)
    {
        (string Id, string Type, string[] Tags)[] fixtures =
        [
            ("gemma-4-26b-a4b-it", "language", []), ("gemma-4-31b-it", "language", []),
            ("lyria-3-clip-preview", "speech", []), ("lyria-3.5", "speech", []),
            (Robotics, "language", ["realtime", "video"]),
            ("gemini-2.5-flash-native-audio-preview", "audio", ["realtime", "video"]),
            ("gemini-transcribe-live-1", "transcription", ["realtime"]),
        ];
        var ids = fixtures.Select(model => model.Id).Append("lyria-4");
        var models = JsonSerializer.Serialize(new { models = ids.Select(id => new { name = "models/" + id, inputTokenLimit = 12345 }) });
        var compatible = JsonSerializer.Serialize(new { data = ids.Select(id => new { id = "models/" + id, type = "model", context_length = 12345 }) });
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/models?pageSize=1000" => FixtureHost.Json(fallback ? "{}" : models),
            "/v1beta/openai/models" when fallback => FixtureHost.Json(compatible),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("{}"),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var response = await host.GetAsync("/v1/models", Key);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Equal(new[] { "language", "speech" }, data.Where(item => (string?)item?["id"] == "google/lyria-4")
            .Select(item => (string?)item?["type"]).Order());
        foreach (var (id, type, tags) in fixtures)
        {
            var item = Assert.Single(data, item => (string?)item?["id"] == "google/" + id)!;
            Assert.Equal(type, item["type"]!.GetValue<string>());
            Assert.Equal(tags, item["tags"]?.AsArray().Select(tag => tag!.GetValue<string>()) ?? []);
            Assert.Equal(12345, item["context_window"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("gemma-4-26b-a4b-it", false)]
    [InlineData("gemma-4-31b-it", true)]
    public async Task Gemma_chat_completions_uses_interactions(string model, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/interactions", request.Path);
            Assert.Equal("2026-05-20", request.Headers["Api-Revision"]);
            Assert.Equal(model, (string?)request.Body!["model"]);
            return FixtureHost.Json("""{"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Gemma fixture answer"}]}]}""");
        }, liveProviders: true);
        const string path = "/v1/chat/completions";
        using var response = await host.PostAsync(path, GatewayTests.Request(path, "google/" + model, stream).ToJsonString(), Key);
        Assert.Contains("Gemma fixture answer", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData("lyria-3-clip-preview", "mp3", "audio/mp3", "audio/mpeg")]
    [InlineData("lyria-3.5", "wav", "audio/wav", "audio/wav")]
    [InlineData("lyria-4", "mp3", "audio/mpeg", "audio/mpeg")]
    [InlineData("lyria-4", "wav", "audio/wav", "audio/wav")]
    public async Task Lyria_generates_one_audio_result_without_tts_configuration(string model, string format, string upstreamMime, string mime)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/interactions", request.Path);
            Assert.Equal("Single music prompt", (string?)request.Body!["input"]);
            Assert.Null(request.Body["generation_config"]);
            Assert.False((bool?)request.Body["store"]);
            Assert.Null(request.Body["previous_interaction_id"]);
            Assert.Equal(format == "wav" ? "audio/wav" : null, (string?)request.Body["response_format"]?["mime_type"]);
            return FixtureHost.Json($$$"""
                {"steps":[{"type":"model_output","content":[{"type":"text","text":"Lyrics"},{"type":"audio","mime_type":"{{{upstreamMime}}}","data":"SUQz"}]}]}
                """);
        }, liveProviders: true);
        using var response = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"google/{{model}}","input":"Single music prompt","response_format":"{{format}}"}
            """, Key);
        response.EnsureSuccessStatusCode();
        Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("ID3"u8.ToArray(), await response.Content.ReadAsByteArrayAsync());
        Assert.DoesNotContain(response.Headers, header => header.Key.Contains("cost", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Robotics_locks_text_output_and_does_not_enable_nonstreaming_robotics()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/auth_tokens", request.Path);
            var setup = request.Body!["bidiGenerateContentSetup"]!;
            Assert.Equal("models/" + Robotics, (string?)setup["model"]);
            Assert.Equal("TEXT", (string?)Assert.Single(setup["generationConfig"]!["responseModalities"]!.AsArray()));
            return FixtureHost.Json("""{"name":"auth_tokens/short-lived"}""");
        }, liveProviders: true);
        using var token = await host.PostAsync("/api/realtime/token/google/" + Robotics, "{}", Key);
        var credential = JsonNode.Parse(await GatewayTests.Success(token))!;
        Assert.Equal("auth_tokens/short-lived", (string?)credential["token"]);
        Assert.EndsWith("v1beta.GenerativeService.BidiGenerateContentConstrained", (string?)credential["url"]);
        using var incompatible = await host.PostAsync("/api/realtime/token/google/gemini-robotics-er-2-preview", "{}", Key);
        Assert.Equal(HttpStatusCode.BadRequest, incompatible.StatusCode);
        Assert.Single(host.Requests);
    }
}
