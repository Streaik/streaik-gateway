using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class GoogleLiveInteractionsTests
{
    private static readonly (string, string) Google = ("X-Google-Key", "live-fixture-key");
    private static readonly string Credential = "auth_tokens/" + new string('a', 64);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_Interaction_models_are_discovered_once_as_realtime_audio_with_video(bool fallback)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/models?pageSize=1000" when fallback => FixtureHost.Json("{}"),
            "/v1beta/models?pageSize=1000" => FixtureHost.Json("""
                {"models":[{"name":"models/gemini-live-1","supportedGenerationMethods":["bidiGenerateContent"]},
                {"name":"models/gemini-live-duplex-1"}]}
                """),
            "/v1beta/openai/models" when fallback => FixtureHost.Json("""
                {"data":[{"id":"models/gemini-live-1"},{"id":"models/gemini-live-duplex-1"}]}
                """),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("{}"),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var response = await host.GetAsync("/v1/models", Google);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var id in new[] { "gemini-live-1", "gemini-live-duplex-1" })
        {
            var model = Assert.Single(models, item => (string?)item?["id"] == "google/" + id)!;
            Assert.Equal("audio", (string?)model["type"]);
            Assert.Equal(new[] { "realtime", "video" }, model["tags"]!.AsArray().Select(tag => (string?)tag).Order().ToArray());
        }
    }

    [Theory]
    [InlineData("gemini-live-1")]
    [InlineData("gemini-live-duplex-1")]
    public async Task Existing_realtime_bootstrap_preserves_native_setup_and_returns_scoped_credential(string model)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/interactions" => FixtureHost.Json("""{"id":"live_123","unused":"not-forwarded"}"""),
            "/v1beta/interactions/live_123/auth_tokens" => FixtureHost.Json($$"""
                {"auth_token":"{{Credential}}","expires_at":"2030-01-01T00:00:00Z"}
                """),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var response = await host.PostAsync($"/api/realtime/token/google/{model}", """
            {"sessionConfig":{"providerOptions":{"google":{"model":"ignored","system_instruction":"Speak naturally",
            "input_mode":"silent","input":[{"type":"user_input","content":[{"type":"text","text":"Earlier message"}]}],
            "tools":[{"type":"google_search"}],"generation_config":{"speech_config":[{"voice":"Fola"}]}}}}}
            """, Google, ("X-OpenAI-Key", "unrelated"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!.AsObject();
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(3, result.Count);
        Assert.Equal(Credential, (string?)result["token"]);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions/live_123", (string?)result["url"]);
        Assert.Equal(1893456000L, (long?)result["expiresAt"]);
        Assert.Collection(host.Requests, request =>
        {
            var body = request.Body!;
            Assert.Equal(model, (string?)body["model"]);
            Assert.False((bool?)body["store"]);
            Assert.Equal("Speak naturally", (string?)body["system_instruction"]);
            Assert.Equal("silent", (string?)body["input_mode"]);
            Assert.Equal("Earlier message", (string?)body["input"]![0]!["content"]![0]!["text"]);
            Assert.Equal("google_search", (string?)body["tools"]![0]!["type"]);
            Assert.Equal("Fola", (string?)body["generation_config"]!["speech_config"]![0]!["voice"]);
        }, request => Assert.NotNull(request.Body!["expire_time"]));
        Assert.All(host.Requests, request =>
        {
            Assert.Equal(Google.Item2, request.Headers["x-goog-api-key"]);
            Assert.DoesNotContain(request.Headers.Keys, name => name.Equals("X-OpenAI-Key", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Theory]
    [InlineData("{\"store\":true}")]
    [InlineData("{\"input\":\"not silent\"}")]
    [InlineData("{\"previous_interaction_id\":\"other\"}")]
    [InlineData("{\"bidiGenerateContentSetup\":{}}")]
    public async Task Invalid_session_options_do_not_create_provider_interactions(string options)
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Unexpected Google request."), liveProviders: true);
        using var response = await host.PostAsync("/api/realtime/token/google/gemini-live-duplex-1",
            "{\"sessionConfig\":{\"providerOptions\":{\"google\":" + options + "}}}", Google);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }
}
