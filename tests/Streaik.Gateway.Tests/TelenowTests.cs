using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class TelenowTests
{
    private const string Agent = "cce90897-5108-45bf-b849-693f0ec352b3";
    private const string Other = "3f9d1c2e-7b0a-4f7e-9a51-2c64d0b8e1aa";
    private const string Socket = "wss://api.telenow.ai/ws/web-agent";
    private const string Route = "/api/realtime/token/telenow/agents/" + Agent;
    private static readonly (string, string) Key = ("X-Telenow-Key", "vai_live_fixture");

    [Fact]
    public async Task Discovery_uses_the_slim_active_agent_catalog_and_preserves_agent_identity()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.telenow.ai", request.Host);
            Assert.Equal(Key.Item2, request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return request.Path switch
            {
                "/api/v1/agents?is_active=true&limit=200&offset=0" => FixtureHost.Json($$"""
                    {"agents":[{"id":"{{Agent}}","name":"Helpdesk","is_active":true},
                     {"id":"invalid","name":"Bad","is_active":true},{"id":"{{Other}}","name":"Paused","is_active":false}],"total":5}
                    """),
                "/api/v1/agents?is_active=true&limit=200&offset=3" => FixtureHost.Json($$"""
                    {"agents":[{"id":"{{Agent}}","name":"Duplicate","is_active":true},
                     {"id":"{{Other}}","name":"Helpdesk","is_active":true}],"total":5}
                    """),
                _ => throw new InvalidOperationException(request.Path)
            };
        }, telenow: true);
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("telenow/", await GatewayTests.Success(unkeyed));
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await GatewayTests.Success(keyed))!["data"]!.AsArray()
            .Where(item => ((string?)item?["id"])?.StartsWith("telenow/", StringComparison.Ordinal) == true).ToArray();
        Assert.Equal(new[] { "telenow/agents/" + Agent, "telenow/agents/" + Other }.Order(), models.Select(item => (string)item!["id"]!).Order());
        Assert.All(models, model =>
        {
            Assert.Equal("audio", (string?)model!["type"]);
            Assert.Equal("Helpdesk", (string?)model["name"]);
            Assert.Equal("realtime", (string?)Assert.Single(model["tags"]!.AsArray()));
        });
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Explicit_starts_broker_fresh_agent_mode_sessions_without_exposing_provider_secrets()
    {
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal("/api/sessions/init-web-call", request.Path);
            Assert.Equal(Key.Item2, request.Headers["X-API-Key"]);
            Assert.Equal("agent", (string?)request.Body!["mode"]);
            Assert.Equal(Agent, (string?)request.Body["agentId"]);
            Assert.Equal("Asha", (string?)request.Body["variables"]!["name"]);
            Assert.Equal("Hello {name}", (string?)request.Body["firstResponse"]);
            return FixtureHost.Json($$"""
                {"success":true,"data":{"sessionId":"session-{{Interlocked.Increment(ref calls)}}","status":"active",
                   "websocketUrl":"{{Socket}}","embedSnippet":"{{Key.Item2}}"}}
                """);
        }, telenow: true);

        using var missing = await host.PostAsync(Route, "{}");
        Assert.False(missing.IsSuccessStatusCode);
        using var badModel = await host.PostAsync("/api/realtime/token/telenow/agents/invalid", "{}", Key);
        Assert.Equal(HttpStatusCode.BadRequest, badModel.StatusCode);
        using var manual = await host.PostAsync(Route, """
            {"sessionConfig":{"providerOptions":{"telenow":{"mode":"manual","toNumber":"+15555550123"}}}}
            """, Key);
        Assert.Equal(HttpStatusCode.BadRequest, manual.StatusCode);
        Assert.Empty(host.Requests);

        for (var start = 1; start <= 2; start++)
        {
            var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var result = await host.PostAsync(Route, """
                {"sessionConfig":{"providerOptions":{"telenow":{"variables":{"name":"Asha"},"firstResponse":"Hello {name}"}}}}
                """, Key);
            Assert.True(result.Headers.CacheControl?.NoStore == true);
            var response = JsonNode.Parse(await GatewayTests.Success(result))!.AsObject();
            Assert.Equal(3, response.Count);
            Assert.Equal($"session-{start}", (string?)response["token"]);
            Assert.Equal(Socket, (string?)response["url"]);
            Assert.InRange((long)response["expiresAt"]!, before + 45, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 45);
        }
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("wss://api.telenow.ai/ws/web-agent?token=leak", "session-1", "active")]
    [InlineData("wss://other.example/ws/web-agent", "session-1", "active")]
    [InlineData(Socket, "vai_live_fixture", "active")]
    [InlineData(Socket, "session-1", "ended")]
    public async Task Invalid_upstream_sessions_are_not_returned_to_clients(string url, string id, string status)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""
            {"success":true,"data":{"sessionId":"{{id}}","status":"{{status}}","websocketUrl":"{{url}}"}}
            """), telenow: true);
        using var result = await host.PostAsync(Route, "{}", Key);
        Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.DoesNotContain(id, await result.Content.ReadAsStringAsync());
    }
}
