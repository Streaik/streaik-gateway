using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.TigerCity;
using Streaik.Providers.TokenFlux;
using Streaik.Providers.VIABLELab;

namespace Streaik.Gateway.Tests;

public sealed class TigerCityTokenFluxVIABLELabTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Generate = "/v1/generate_response", Vetting = "/v1/chat/vetting";
    private const string Native = """{"values":[null,false,9007199254740993,{"level":2}]}""";
    private const string Model = "vendor/Model";
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    [Fact]
    public async Task Discovery_uses_the_live_catalogs_only_with_credentials()
    {
        await using var host = await Start(request => request.Host switch
        {
            "tigercity.ai" => FixtureHost.Json("""[{"id":"vendor/Model","name":"Tiger","description":"Tiger description"},{"id":"inactive","active":false}]"""),
            "tokenflux.ai" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","context_length":64000,"pricing":{"prompt":"0.000001","completion":0.000003,"input_cache_read":"0.0000005","input_cache_write":0.0000015}}]}
                """),
            "api.viablelab.org" => FixtureHost.Json("""
                {"available_models":[{"id":"vendor/Model","context_window":8000,"max_output_tokens":2000,"owned_by":"vendor","description":"Course model"}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(unconfigured))!["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("tigercity"), Key("tokenflux"), Key("viablelab"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(4, models.Count);
        Assert.Equal("Tiger", (string?)models[$"tigercity/{Model}"]!["name"]);
        var token = models[$"tokenflux/{Model}"]!;
        Assert.Equal(64000, (int?)token["context_window"]);
        Assert.Equal(0.000003m, (decimal?)token["pricing"]!["output"]);
        Assert.Equal(0.0000005m, (decimal?)token["pricing"]!["input_cache_read"]);
        Assert.Equal(0.0000015m, (decimal?)token["pricing"]!["input_cache_write"]);
        var vet = models[$"viablelab/{Model}/vetting"]!;
        Assert.Equal(8000, (int?)vet["context_window"]);
        Assert.Equal(2000, (int?)vet["max_tokens"]);
        Assert.Equal("Course model", (string?)vet["description"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            var provider = request.Host == "api.viablelab.org" ? "viablelab" : request.Host.Split('.')[0];
            Assert.Equal("/v1/models", request.Path);
            Assert.Equal($"Bearer {Key(provider).Item2}", request.Headers["Authorization"]);
        });
    }

    [Theory]
    [InlineData("tokenflux", Chat, false, Chat)]
    [InlineData("tokenflux", Chat, true, Chat)]
    [InlineData("tokenflux", Responses, false, Chat)]
    [InlineData("tokenflux", Responses, true, Chat)]
    [InlineData("tokenflux", Messages, false, Messages)]
    [InlineData("tokenflux", Messages, true, Messages)]
    [InlineData("tokenflux", Web, true, Chat)]
    [InlineData("viablelab", Chat, false, Chat)]
    [InlineData("viablelab", Chat, true, Chat)]
    [InlineData("viablelab", Responses, true, Chat)]
    [InlineData("viablelab", Messages, false, Chat)]
    [InlineData("viablelab", Web, true, Chat)]
    [InlineData("viablelab", Chat, false, Vetting)]
    [InlineData("viablelab", Messages, false, Vetting)]
    public async Task Compatible_routes_and_vetting_keep_raw_options(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(sent => FixtureHost.Reply(sent.Path == Vetting ? sent with { Path = Chat } : sent));
        var model = $"{provider}/{Model}" + (upstream == Vetting ? "/vetting" : "");
        var request = Turn(provider, route, model, stream);
        (string, string)[] headers = upstream == Messages ? [Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta")] : [Key(provider)];
        using var response = await host.PostAsync(route, request.ToJsonString(), headers);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        if (upstream == Chat || upstream == Vetting || !stream) Assert.Contains("future_response", body);
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal(provider == "tokenflux" ? "tokenflux.ai" : "api.viablelab.org", sent.Host);
        Assert.Equal(upstream, sent.Path);
        AssertOutbound(sent, provider, stream);
        if (upstream == Messages)
        {
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        }
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Web)]
    public async Task Vetting_streams_are_rejected_without_calling_the_provider(string route)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Vetting must not go upstream."));
        var request = Turn("viablelab", route, $"viablelab/{Model}/vetting", stream: true);
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("viablelab"));
        Assert.Contains("VIABLELab vetting does not support streaming", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task TokenFlux_preserves_embeddings_and_safe_native_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            AssertOutbound(request, "tokenflux", false);
            Assert.Equal("[\"one\"]", request.Body!["input"]!.ToJsonString());
            var response = FixtureHost.Json($$$"""
                {"object":"list","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},
                 "trace":{{{Native}}},"credentials":{"api_key":"fixture-tokenflux"}}
                """);
            response.Headers.Add("x-request-id", "embedding-fixture");
            response.Headers.Add("Set-Cookie", "do-not-return");
            return response;
        });
        using var response = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"tokenflux/{{{{Model}}}}","values":["one"],"providerOptions":{"tokenflux":{"input":"ignored","native_option":{{{{Native}}}},"authorization":"ignored"}}}
            """, Key("tokenflux"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("embedding-fixture", wire);
        Assert.DoesNotContain("do-not-return", wire);
        Assert.DoesNotContain("fixture-tokenflux", wire);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal(0.5, (double?)result["embeddings"]![0]![0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), result["response"]!["body"]!["trace"]));
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task TigerCity_bridges_keep_text_usage_status_and_raw_metadata(string route, bool stream)
    {
        await using var host = await Start(sent => sent.Headers.GetValueOrDefault("Accept") == "application/x-ndjson" ? Ndjson($$"""
            {"type":"info","message":"Preparing","detail":{{Native}}}
            {"type":"delta","delta":"hel","future_delta":true}
            {"type":"delta","delta":"lo"}
            {"type":"stop","stop_reason":"stop","usage":{"input_tokens":8,"output_tokens":3,"duration_ms":12.5},"trace":{{Native}},"api_key":"fixture-tigercity"}
            """) : FixtureHost.Json($$"""
            {"id":"native-id","message":{"role":"assistant","content":"hello"},"usage":{"input_tokens":8,"output_tokens":3},"trace":{{Native}},"api_key":"fixture-tigercity"}
            """));
        var request = Turn("tigercity", route, $"tigercity/{Model}", stream);
        if (route == Responses)
        {
            request["instructions"] = "System rules";
            request["input"] = JsonNode.Parse("""[{"role":"user","content":"earlier"},{"role":"assistant","content":"answer"},{"role":"user","content":"latest"}]""");
            request["temperature"] = 0.3;
            request["top_p"] = 0.8;
        }
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("tigercity"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(stream ? "hel" : "hello", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("fixture-tigercity", wire);
        if (route == Web)
        {
            var activity = GatewayTests.Part(wire, "tool-input-available");
            Assert.True((bool?)activity["providerExecuted"]);
            Assert.Equal("tigercity_info", (string?)activity["toolName"]);
            var finish = GatewayTests.Part(wire, "finish");
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), finish["messageMetadata"]!["providerMetadata"]!["tigercity"]!["trace"]));
        }
        if (route == Responses)
        {
            var result = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            Assert.Equal(11, (int?)result["usage"]!["total_tokens"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), result["providerMetadata"]!["tigercity"]!["trace"]));
            Assert.Contains(stream ? "Preparing" : "native-id", wire);
        }
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal(("tigercity.ai", Generate), (sent.Host, sent.Path));
        AssertOutbound(sent, "tigercity", stream);
        if (route == Responses)
        {
            Assert.Equal(0.3, (double?)sent.Body!["temperature"]);
            Assert.Equal(0.8, (double?)sent.Body["top_p"]);
            Assert.Equal(new[] { "System rules", "earlier", "answer", "latest" }, sent.Body["messages"]!.AsArray().Select(turn => (string?)turn!["content"]));
        }
    }

    [Theory]
    [InlineData("""{"type":"stop","stop_reason":"max_tokens"}""", "response.incomplete")]
    [InlineData("""{"type":"error","message":"stream rejected"}""", "response.failed")]
    [InlineData("", "response.failed")]
    public async Task TigerCity_distinguishes_incomplete_failed_and_truncated_streams(string terminal, string expected)
    {
        await using var host = await Start(_ => Ndjson("""{"type":"delta","delta":"partial"}""" + "\n" + terminal));
        using var response = await host.PostAsync(Responses, $$"""{"model":"tigercity/{{Model}}","input":"test","stream":true}""", Key("tigercity"));
        var wire = await GatewayTests.Success(response);
        var result = GatewayTests.Part(wire, expected)["response"]!;
        Assert.DoesNotContain("response.completed", wire);
        if (expected == "response.incomplete") Assert.Equal("max_output_tokens", (string?)result["incomplete_details"]!["reason"]);
        else Assert.Equal("tigercity_turn_failed", (string?)result["error"]!["code"]);
    }

    private static JsonObject Turn(string provider, string route, string model, bool stream)
    {
        var request = GatewayTests.Request(route, model, stream);
        var options = JsonNode.Parse($$$"""{"native_option":{{{Native}}},"model":"wrong","stream":false,"authorization":"do-not-forward","headers":{"bad":true}}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        return request;
    }

    private static void AssertOutbound(FixtureHost.UpstreamRequest sent, string provider, bool stream)
    {
        Assert.Equal($"Bearer {Key(provider).Item2}", sent.Headers["Authorization"]);
        Assert.Equal(Model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["native_option"]));
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["headers"]);
    }

    private static HttpResponseMessage Ndjson(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text + "\n", Encoding.UTF8, "application/x-ndjson")
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddTigerCity().AddTokenFlux().AddVIABLELab(),
            additionalHttpClients: ["tigercity", "tokenflux", "viablelab"]);
}
