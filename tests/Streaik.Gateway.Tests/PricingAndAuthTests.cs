using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Identity.Web;
using Streaik.Gateway.AzureAuth;
using Streaik.Gateway.Sample;
using Streaik.Windows.Hosting;
using Streaik.ChatCompletions.Models;
using Streaik.Providers;
using Streaik.Telemetry;
using Streaik.Telemetry.Mcp;
using Streaik.Telemetry.SqlServer;

namespace Streaik.Gateway.Tests;

public sealed class PricingAndAuthTests
{
    [Fact]
    public void Header_hosts_register_public_providers_without_enabling_host_only_services()
    {
        var services = new ServiceCollection();
        services.AddHeaderAuthProviders(new ConfigurationBuilder().AddInMemoryCollection().Build());
        var ids = services.Select(service => service.ImplementationInstance).OfType<ProviderRegistration>().Select(row => row.Id).ToHashSet();
        foreach (var id in new[] { "khayaai", "navana", "mayaresearch", "suissespeech", "aircapsai", "broadrouter", "audiopodai", "siemaai" })
            Assert.Contains(id, ids);
        foreach (var id in new[] { "alemplus", "azure", "condensechat", "cheaperinference" }) Assert.DoesNotContain(id, ids);
    }

    [Fact]
    public void Loopback_accepts_provider_id_separators_but_rejects_malformed_header_names()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """{"X-sample_id-Key":"fixture","X-siemaai-Key":"second"}""");
            var headers = new Microsoft.AspNetCore.Http.HeaderDictionary();
            LocalProviderHeaders.Load(file).Apply(headers);
            Assert.Equal("fixture", headers["X-sample_id-Key"].ToString());
            Assert.Equal("second", headers["X-siemaai-Key"].ToString());
            File.WriteAllText(file, """{"X-sample/id-Key":"fixture"}""");
            Assert.Throws<InvalidOperationException>(() => LocalProviderHeaders.Load(file));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("default", "0.001065")]
    [InlineData("flex", "0.0005325")]
    [InlineData("priority", "0.00213")]
    [InlineData("unknown", null)]
    public async Task OpenAI_prices_the_served_tier_including_cached_input(string tier, string? expected)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""
            {"id":"c","model":"gpt-5.4-mini","service_tier":"{{tier}}","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100,"prompt_tokens_details":{"cached_tokens":200} } }
            """));
        using var reply = await host.PostAsync("/v1/chat/completions", """
            {"model":"openai/gpt-5.4-mini","service_tier":"auto","messages":[{"role":"user","content":"test"}]}
            """, ("x-openai-key", "openai-fixture"));
        var wire = JsonNode.Parse(await GatewayTests.Success(reply))!;
        Assert.Equal(expected is null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            (decimal?)wire["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task OpenAI_responses_do_not_use_the_standard_card_when_priority_is_unpriced()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"resp_cost","object":"response","created_at":1,"model":"gpt-5.2-pro","status":"completed","output":[],
             "service_tier":"priority","usage":{"input_tokens":100,"output_tokens":10,"total_tokens":110}}
            """));
        using var reply = await host.PostAsync("/v1/responses", """{"model":"openai/gpt-5.2-pro","input":"test"}""", ("x-openai-key", "openai-fixture"));
        Assert.Null(JsonNode.Parse(await GatewayTests.Success(reply))!["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task OpenAI_stream_keeps_the_tier_on_a_later_usage_frame()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            """{"id":"c","model":"gpt-5.4-mini","service_tier":"flex","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            """{"id":"c","model":"gpt-5.4-mini","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100}}""", "[DONE]"));
        using var reply = await host.PostAsync("/v1/chat/completions", """
            {"model":"openai/gpt-5.4-mini","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"test"}]}
            """, ("x-openai-key", "openai-fixture"));
        Assert.Contains(Frames(await GatewayTests.Success(reply)), frame => (decimal?)frame["metadata"]?["gateway"]?["cost"] == .0006m);
    }

    [Theory]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/api/chat", true)]
    public async Task Anthropic_cache_rates_survive_every_gateway_protocol(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync();
        var request = GatewayTests.Request(route, "anthropic/claude-mythos-5-1", stream);
        if (route == "/v1/chat/completions" && stream)
            request["stream_options"] = new JsonObject { ["include_usage"] = true };
        using var result = await host.PostAsync(route, request.ToJsonString(), ("X-Anthropic-Key", "fixture"), GatewayTests.AnthropicVersion);
        var body = await GatewayTests.Success(result);
        var envelopes = stream ? Frames(body) : [JsonNode.Parse(body)!];
        var estimate = Assert.Single(envelopes.Select(e => (e["response"] ?? e)["metadata"]?["gateway"] ??
            e["messageMetadata"]?["providerMetadata"]?["gateway"]).OfType<JsonNode>(), gateway => gateway["cost"] is not null);
        Assert.Equal(0.0002105m, estimate["cost"]!.GetValue<decimal>()); // six uncached, two cache reads, three output
    }

    [Theory]
    [InlineData("/v1/messages", 0)]
    [InlineData("/v1/messages", 2)]
    [InlineData("/api/chat", 0)]
    [InlineData("/api/chat", 2)]
    public async Task Anthropic_code_execution_usage_does_not_hide_known_costs(string route, int searches)
    {
        var delta = JsonNode.Parse(FixtureHost.MessageDelta)!;
        delta["usage"]!["server_tool_use"] = new JsonObject { ["code_execution_requests"] = 4, ["web_search_requests"] = searches, ["web_fetch_requests"] = 1 };
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(FixtureHost.MessageStart, delta.ToJsonString(), FixtureHost.MessageStop));
        var request = GatewayTests.Request(route, "anthropic/claude-mythos-5-1", true);
        using var result = await host.PostAsync(route, request.ToJsonString(), ("X-Anthropic-Key", "fixture"), GatewayTests.AnthropicVersion);
        var frames = Frames(await GatewayTests.Success(result));
        var gateway = Assert.Single(frames.Select(e => e["metadata"]?["gateway"] ?? e["messageMetadata"]?["providerMetadata"]?["gateway"])
            .OfType<JsonNode>(), e => e["cost"] is not null);
        Assert.Equal(0.0002105m + searches * 0.01m, (decimal)gateway["cost"]!);
        if (route == "/v1/messages")
            Assert.True(JsonNode.DeepEquals(delta["usage"]!["server_tool_use"], frames.Single(e => (string?)e["type"] == "message_delta")["usage"]!["server_tool_use"]));
    }

    [Fact]
    public async Task Provider_cost_and_metadata_are_not_overwritten_by_gateway_estimate()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"chat_1","model":"gpt-5.2-2025-12-11","choices":[],"metadata":{"client_tag":"keep"},"usage":{"prompt_tokens":10,"completion_tokens":3,"total_tokens":13,"prompt_tokens_details":{"cached_tokens":2},"cost":0.123}}
            """));
        using var result = await host.PostAsync("/v1/chat/completions", GatewayTests.Request("/v1/chat/completions", "openai/gpt-5.2-2025-12-11", false).ToJsonString(), ("X-OpenAI-Key", "fixture"));
        var payload = await GatewayTests.Success(result);
        var body = JsonNode.Parse(payload)!;
        Assert.Equal(0.123m, body["usage"]!["cost"]!.GetValue<decimal>());
        Assert.Equal("keep", body["metadata"]!["client_tag"]!.GetValue<string>());
        Assert.Equal(0.00005635m, body["metadata"]!["gateway"]!["cost"]!.GetValue<decimal>());
        var typed = JsonSerializer.Deserialize<ChatCompletion>(payload)!;
        Assert.Equal("keep", typed.Metadata!["client_tag"]);
        Assert.Equal(0.00005635m, typed.MetadataExtensions!["gateway"].GetProperty("cost").GetDecimal());
    }

    [Fact]
    public async Task Unpriced_models_do_not_report_zero_cost()
    {
        await using var host = await FixtureHost.StartAsync();
        using var result = await host.PostAsync("/v1/responses", GatewayTests.Request("/v1/responses", "openai/unknown", false).ToJsonString(), ("X-OpenAI-Key", "fixture"));
        Assert.Null(JsonNode.Parse(await GatewayTests.Success(result))!["metadata"]?["gateway"]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Entra_identity_is_checked_and_never_forwarded_as_provider_auth(bool legacyIssuer, bool telemetry)
    {
        var tenant = Guid.NewGuid().ToString("D");
        using var rsa = RSA.Create(2048);
        var signing = new RsaSecurityKey(rsa) { KeyId = "fixture-signing-key" };
        var publicKey = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = signing.KeyId };
        var jwks = JsonSerializer.Serialize(new JsonWebKeySet { Keys = { JsonWebKeyConverter.ConvertFromRSASecurityKey(publicKey) } });
        await using var host = await FixtureHost.StartAsync(upstream: r => r.Path == "/v1/realtime/client_secrets" && r.Host == "api.kittenml.com"
            ? FixtureHost.Json("""{"value":"ek_fixture","expires_at":1900000000}""")
            : r.Host == "api.fourhz.ai" ? FixtureHost.Json("""{"token":"temporary-asr"}""")
            : r.Host == "api.omnara.com" ? FixtureHost.Json("""{"data":[]}""") : FixtureHost.Reply(r),
            additionalHttpClients: ["aiand", "qevron", "kittenml", "fourhz", "omnara", "qualquermodelo"], configureHost: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AzureAd:TenantId"] = tenant,
                ["AzureAd:Audience"] = "streaik-fixture",
                ["Providers:aiand:ApiKey"] = "host-owned-fixture-key",
                ["Providers:qevron:ApiKey"] = "host-owned-fixture-key",
                ["Providers:kittenml:ApiKey"] = "host-owned-fixture-key",
                ["Providers:qualquermodelo:ApiKey"] = "host-owned-fixture-key",
                ["Providers:omnara:ApiKey"] = "host-owned-fixture-key",
                ["Providers:fourhz:ApiKey"] = "host-owned-fixture-key",
                ["Providers:openai:ApiKey"] = "host-owned-fixture-key" });
            builder.Services.AddAIAND().AddQevron().AddKittenML().AddQualquerModelo().AddOmnara().AddFourHz();
            EntraGatewayAuth.Add(builder.Services, builder.Configuration.GetSection("AzureAd"));
            builder.Services.AddStreaikSqlUsageTelemetry<EntraUsageUserIdResolver>(telemetry
                ? "Server=localhost;Database=StreaikTelemetry;Integrated Security=true" : null);
            if (telemetry) builder.Services.AddSingleton<IUsageReader>(new FixtureUsageReader());
            builder.Services.AddStreaikGatewayMcp(builder.Configuration);
            // JwtBearer and Microsoft.Identity.Web's issuer validator each load discovery metadata.
            const string discoveryClient = "entra-fixture";
            builder.Services.AddHttpClient(discoveryClient)
                .ConfigurePrimaryHttpMessageHandler(() => new EntraDiscoveryHandler(tenant, jwks));
            builder.Services.Configure<AadIssuerValidatorOptions>(options => options.HttpClientName = discoveryClient);
            builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
                .Configure<IHttpClientFactory>((options, clients) => options.Backchannel = clients.CreateClient(discoveryClient));
        }, authorization: EntraGatewayAuth.Access, configureApp: app =>
        {
            app.UseCors();
            app.MapStreaikGatewayMcp(EntraGatewayAuth.Access, advertiseEntraBearer: true);
        });

        var request = GatewayTests.Request("/v1/responses", "openai/test", false).ToJsonString();
        async Task Check(string? token, HttpStatusCode expected)
        {
            var before = host.Requests.Count;
            using var result = token is null
                ? await host.PostAsync("/v1/responses", request, ("X-OpenAI-Key", "not-auth"))
                : await host.PostAsync("/v1/responses", request, ("Authorization", $"Bearer {token}"), ("X-OpenAI-Key", "decoy"));
            Assert.True(expected == result.StatusCode,
                $"Expected {expected}, got {result.StatusCode}. {string.Join(", ", result.Headers.WwwAuthenticate)}");
            Assert.Equal(before + (expected == HttpStatusCode.OK ? 1 : 0), host.Requests.Count);
        }
        // The gateway doesn't require a configured scope or role. Microsoft.Identity.Web still validates each token.
        await Check(Token(scope: "Fixture.Read"), HttpStatusCode.OK);
        await Check(Token(role: "Fixture.App"), HttpStatusCode.OK);
        await Check(null, HttpStatusCode.Unauthorized);
        await Check(Token(scope: "Fixture.Read", aud: "wrong"), HttpStatusCode.Unauthorized);
        await Check(Token(scope: "Fixture.Read", iss: "https://issuer.example"), HttpStatusCode.Unauthorized);
        await Check(Token(scope: "Fixture.Read", tid: Guid.NewGuid().ToString("D")), HttpStatusCode.Unauthorized);

        foreach (var provider in new[] { "aiand", "qevron", "kittenml", "fourhz", "qualquermodelo" })
        {
            var path = provider switch { "kittenml" => "/api/realtime/token/kittenml/kitten-asr-pro-enhanced",
                "fourhz" => "/api/realtime/token/fourhz/fourhz-spectrum", "qualquermodelo" => "/v1/chat/completions", _ => "/v1/responses" };
            var body = provider is "kittenml" or "fourhz" ? "{}" : GatewayTests.Request(path, provider + "/vendor/Model", false).ToJsonString();
            using var result = await host.PostAsync(path, body, ("Authorization", $"Bearer {Token(scope: "Fixture.Read")}"), ($"X-{provider}-Key", "decoy"));
            Assert.DoesNotContain("host-owned-fixture-key", await GatewayTests.Success(result));
            Assert.False(host.Requests.Last().Headers.ContainsKey($"X-{provider}-Key"));
        }

        using var export = await host.Client.GetAsync("/v0.1/servers");
        var servers = (await GatewayMcpTests.ReadAsync(export))["servers"]!.AsArray();
        Assert.Equal(telemetry ? 5 : 4, servers.Count);
        Assert.Equal(telemetry, servers.Any(entry => entry!["server"]!["name"]!.GetValue<string>().EndsWith("/ai-telemetry", StringComparison.Ordinal)));
        foreach (var entry in servers)
        {
            var server = entry!["server"]!;
            var remote = server["remotes"]![0]!;
            var id = server["name"]!.GetValue<string>().Split('/')[^1];
            Assert.Equal(new Uri(host.Client.BaseAddress!, $"/{id}").AbsoluteUri, remote["url"]!.GetValue<string>());
            var header = Assert.Single(remote["headers"]!.AsArray())!;
            Assert.Equal("Authorization", header["name"]!.GetValue<string>());
            Assert.Equal("Bearer {access_token}", header["value"]!.GetValue<string>());
            Assert.True(header["isRequired"]!.GetValue<bool>());
            var tokenInput = Assert.Single(header["variables"]!.AsObject());
            Assert.Equal("access_token", tokenInput.Key);
            Assert.True(tokenInput.Value!["isSecret"]!.GetValue<bool>());
            Assert.False(tokenInput.Value.AsObject().ContainsKey("default"));
            Assert.Equal(remote["url"]!.GetValue<string>(), server["_meta"]!["net.streaik/entra-protected-remotes"]![0]!.GetValue<string>());
        }
        const string endpoint = "/ai-responses";
        using var legacy = await GatewayMcpTests.SendAsync(host.Client, "/mcp/ai-responses", "tools/list");
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        using var challenge = await GatewayMcpTests.SendAsync(host.Client, endpoint, "tools/list");
        Assert.Equal(HttpStatusCode.Unauthorized, challenge.StatusCode);
        Assert.Equal("Bearer", Assert.Single(challenge.Headers.WwwAuthenticate).Scheme);
        using var wrongAudience = await GatewayMcpTests.SendAsync(host.Client, endpoint, "tools/list", bearer: Token(scope: "Fixture.Read", aud: "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAudience.StatusCode);
        using var mcpResult = await GatewayMcpTests.SendAsync(host.Client, endpoint, "tools/call", "ai_responses_execute",
            "openai/test", bearer: Token(scope: "Fixture.Read"));
        Assert.NotNull((await GatewayMcpTests.ReadAsync(mcpResult))["result"]?["structuredContent"]);
        using var telemetryChallenge = await GatewayMcpTests.SendAsync(host.Client, TelemetryMcp.Path, "tools/list");
        Assert.Equal(telemetry ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound, telemetryChallenge.StatusCode);
        if (telemetry)
        {
            using var invalidTelemetry = await GatewayMcpTests.SendAsync(host.Client, TelemetryMcp.Path, "tools/list", bearer: Token(scope: "Fixture.Read", aud: "agents"));
            Assert.Equal(HttpStatusCode.Unauthorized, invalidTelemetry.StatusCode);
            using var tools = await GatewayMcpTests.SendAsync(host.Client, TelemetryMcp.Path, "tools/list", bearer: Token(scope: "Fixture.Read"));
            var definitions = (await GatewayMcpTests.ReadAsync(tools))["result"]!["tools"]!.AsArray();
            Assert.Equal(4, definitions.Count);
            foreach (var name in new[] { "ai_telemetry_list_users", "ai_telemetry_list_events" })
            {
                var tool = Assert.Single(definitions, definition => (string?)definition!["name"] == name);
                Assert.NotNull(tool!["outputSchema"]!["properties"]!["items"]!["items"]!["properties"]!["clientName"]);
                using var call = await GatewayMcpTests.SendAsync(host.Client, TelemetryMcp.Path, "tools/call", name,
                    bearer: Token(scope: "Fixture.Read"), arguments: new { });
                var items = (await GatewayMcpTests.ReadAsync(call))["result"]!["structuredContent"]!["items"]!.AsArray();
                Assert.Equal("Team Chat (web)", (string?)Assert.Single(items)!["clientName"]);
            }
        }

        Assert.All(host.Requests, received =>
        {
            Assert.Equal(received.Host == "api.fourhz.ai" ? "host-owned-fixture-key" : "Bearer host-owned-fixture-key", received.Headers["Authorization"]);
            Assert.DoesNotContain("X-OpenAI-Key", received.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        });

        string Token(string? scope = null, string? role = null, string aud = "streaik-fixture", string? iss = null, string? tid = null)
        {
            tid ??= tenant;
            var claims = new Dictionary<string, object> { ["tid"] = tid, ["oid"] = "fixture-user", ["ver"] = legacyIssuer ? "1.0" : "2.0" };
            if (scope is not null) claims["scp"] = scope;
            if (role is not null) claims["roles"] = new[] { role };
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor { Issuer = iss ?? EntraIssuer(tid, legacyIssuer), Audience = aud,
                Claims = claims, SigningCredentials = new(signing, SecurityAlgorithms.RsaSha256), Expires = DateTime.UtcNow.AddMinutes(5) });
        }
    }

    private static string EntraAuthority(string tenant) => $"https://login.microsoftonline.com/{tenant}";

    private static string EntraIssuer(string tenant, bool legacy)
        => legacy ? $"https://sts.windows.net/{tenant}/" : $"{EntraAuthority(tenant)}/v2.0";

    private sealed class EntraDiscoveryHandler(string tenant, string jwks) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var authority = EntraAuthority(tenant);
            var keys = $"{authority}/discovery/keys";
            HttpResponseMessage Discovery(bool legacy) => FixtureHost.Json(JsonSerializer.Serialize(new
                { issuer = EntraIssuer(tenant, legacy), jwks_uri = keys }));
            return Task.FromResult(request.RequestUri?.AbsoluteUri switch
            {
                var uri when uri == $"{authority}/.well-known/openid-configuration" => Discovery(legacy: true),
                var uri when uri == $"{authority}/v2.0/.well-known/openid-configuration" => Discovery(legacy: false),
                var uri when uri == keys => FixtureHost.Json(jwks),
                _ => FixtureHost.Json("{}", HttpStatusCode.NotFound)
            });
        }
    }

    private static JsonNode[] Frames(string sse) => sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!).ToArray();

    [Fact]
    public void Existing_AIHappy_settings_are_a_fallback_not_an_override()
    {
        var settings = new ConfigurationManager();
        settings.AddInMemoryCollection(new Dictionary<string, string?> { ["AIServices:OpenAI:ApiKey"] = "legacy-openai",
            ["AIServices:Anthropic:ApiKey"] = "legacy-anthropic", ["Providers:anthropic:ApiKey"] = "current-anthropic",
            ["AIServices:Deepgram:ApiKey"] = "legacy-deepgram", ["DEEPGRAM_API_KEY"] = "env-deepgram" });
        VaultProviderKeys.AddLegacySettings(settings, [new("openai", []), new("anthropic", []), new("deepgram", [])]);
        Assert.Equal("legacy-openai", settings["Providers:openai:ApiKey"]);
        Assert.Equal("current-anthropic", settings["Providers:anthropic:ApiKey"]);
        Assert.Null(settings["Providers:deepgram:ApiKey"]);
    }

    [Fact]
    public void Gateway_and_providers_do_not_depend_on_unified_or_Azure_host_packages()
    {
        foreach (var assembly in new[] { typeof(StreaikGateway).Assembly, typeof(IProviderCredentials).Assembly })
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name => name.Name!.Contains("Unified", StringComparison.OrdinalIgnoreCase)
                || name.Name.StartsWith("AIHappey", StringComparison.Ordinal) || name.Name.StartsWith("Azure.", StringComparison.Ordinal));
    }
}
