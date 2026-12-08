using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class GoogleWorldTests
{
    private const string Route = "/api/realtime/token/google/genie-4";
    private static readonly (string, string) Google = ("X-Google-Key", "world-fixture-key");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Advertised_Genie_model_is_a_realtime_language_model(bool useFallback)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/models?pageSize=1000" => useFallback ? FixtureHost.Json("{}") : FixtureHost.Json("""
                {"models":[{"name":"models/genie-4","displayName":"Genie 4"}]}
                """),
            "/v1beta/openai/models" when useFallback => FixtureHost.Json("""{"data":[{"id":"models/genie-4"}]}"""),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("{}"),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var response = await host.GetAsync("/v1/models", Google);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var model = Assert.Single(models, item => (string?)item?["id"] == "google/genie-4")!;
        Assert.Equal("language", (string?)model["type"]);
        Assert.Equal("realtime", (string?)Assert.Single(model["tags"]!.AsArray()));
    }

    [Fact]
    public async Task Existing_token_contract_returns_only_scoped_credential_and_resource_url()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/interactions" => FixtureHost.Json("""{"id":"interact_123"}"""),
            "/v1beta/interactions/interact_123/auth_tokens" => FixtureHost.Json("""
                {"auth_token":"auth_tokens/short-lived","expires_at":"2030-01-01T00:00:00Z","unrelated":"not-forwarded"}
                """),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var response = await host.PostAsync(Route, "{}", Google, ("X-OpenAI-Key", "unrelated"));
        var output = await GatewayTests.Success(response);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(Google.Item2, output);
        var payload = JsonNode.Parse(output)!.AsObject();
        Assert.Equal(3, payload.Count);
        Assert.Equal("auth_tokens/short-lived", (string?)payload["token"]);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions/interact_123", (string?)payload["url"]);
        Assert.Equal(1893456000L, (long?)payload["expiresAt"]);
        Assert.Collection(host.Requests,
            request => Assert.Equal("genie-4", (string?)request.Body!["model"]),
            request =>
            {
                var deadline = DateTimeOffset.Parse((string)request.Body!["expire_time"]!);
                Assert.InRange(deadline, DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow.AddMinutes(2));
            });
        Assert.All(host.Requests, request =>
        {
            Assert.Equal(Google.Item2, request.Headers["x-goog-api-key"]);
            Assert.DoesNotContain(request.Headers.Keys, name => name.Equals("X-OpenAI-Key", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task Rejects_Gemini_Live_setup_before_creating_a_world()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("{}"), liveProviders: true);
        using var response = await host.PostAsync(Route, """
            {"sessionConfig":{"providerOptions":{"google":{"bidiGenerateContentSetup":{}}}}}
            """, Google);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }
}
