using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class NRPNautilusOmniaKeyOpenLimitsTests
{
    private const string Nrp = "nrpnautilus", Omnia = "omniakey", Limits = "openlimits";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Model = "vendor/Model";

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddNRPNautilus().AddOmniaKey().AddOpenLimits(),
            configureHost: builder =>
            {
                builder.Configuration["Providers:nrpnautilus:AllowKeylessModelListing"] = "true";
                builder.Configuration["Providers:openlimits:AllowKeylessModelListing"] = "true";
            }, additionalHttpClients: [Nrp, Omnia, Limits]);

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");

    [Fact]
    public async Task Discovery_keeps_public_catalogs_anonymous_and_uses_current_OmniaKey_credentials()
    {
        await using var host = await Start(r => (r.Host, r.Path, r.Headers.GetValueOrDefault("Authorization")) switch
        {
            ("ellm.nrp-nautilus.io" or "openlimits.app", "/v1/models", null) => FixtureHost.Reply(r),
            ("omniakey.com", "/v1/models", "Bearer fixture-omniakey") => FixtureHost.Reply(r),
            ("omniakey.com", "/v1/models", "Bearer other-tenant") => FixtureHost.Json("""{"data":[{"id":"other"}]}"""),
            _ => throw new InvalidOperationException("Unexpected catalog request.")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var catalog = JsonNode.Parse(await GatewayTests.Success(anonymous))!["data"]!.AsArray();
        Assert.Equal(2, catalog.Count);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));

        using var first = await host.GetAsync("/v1/models", Key(Nrp), Key(Omnia), Key(Limits));
        var models = JsonNode.Parse(await GatewayTests.Success(first))!["data"]!.AsArray();
        foreach (var id in new[] { Nrp, Omnia, Limits })
        {
            var model = Assert.Single(models, m => (string?)m?["id"] == $"{id}/{Model}")!;
            Assert.Equal("language", (string?)model["type"]);
            Assert.Equal("fixture", (string?)model["owned_by"]);
        }
        using var second = await host.GetAsync("/v1/models", (Key(Omnia).Name, "other-tenant"));
        var current = JsonNode.Parse(await GatewayTests.Success(second))!["data"]!.AsArray();
        Assert.Contains(current, m => (string?)m?["id"] == "omniakey/other");
        Assert.DoesNotContain(current, m => (string?)m?["id"] == $"{Omnia}/{Model}");
    }

    [Theory]
    [InlineData(Nrp, Chat, Chat)]
    [InlineData(Nrp, Messages, Chat)]
    [InlineData(Nrp, Responses, Chat)]
    [InlineData(Nrp, Vercel, Chat)]
    [InlineData(Omnia, Chat, Chat)]
    [InlineData(Omnia, Messages, Messages)]
    [InlineData(Omnia, Responses, Responses)]
    [InlineData(Omnia, Vercel, Chat)]
    [InlineData(Limits, Chat, Chat)]
    [InlineData(Limits, Messages, Messages)]
    [InlineData(Limits, Responses, Responses)]
    [InlineData(Limits, Vercel, Responses)]
    public async Task Text_routes_preserve_scoped_options_and_response_extensions(string id, string route, string upstream)
    {
        await using var host = await Start(FixtureHost.Reply);
        foreach (var stream in route == Vercel ? new[] { true } : new[] { false, true })
        {
            var request = GatewayTests.Request(route, $"{id}/{Model}", stream);
            var options = JsonNode.Parse("""
                {"trace":{"values":[null,true,{"opaque":2}]},"model":"forged","messages":["forged"],"input":"forged",
                 "headers":{"X-Injected":"forged"},"authorization":"forged"}
                """)!;
            options["stream"] = !stream;
            if (route == Messages && id == Nrp) request[id] = options;
            else request[route == Vercel || route == Chat ? "providerMetadata" : "providerOptions"] = new JsonObject
            {
                [id] = options, ["another"] = new JsonObject { ["foreign"] = "forged" }
            };
            if (route == upstream) request["future_wire_field"] = "untouched";
            using var response = await host.PostAsync(route, request.ToJsonString(), Key(Nrp), Key(Omnia), Key(Limits),
                GatewayTests.AnthropicVersion, ("anthropic-beta", "fixture-beta"));
            var wire = await GatewayTests.Success(response);
            Assert.Contains("hello", wire);
            Assert.Contains(upstream == Messages && stream ? "future_content" : "future_response", wire);
            var sent = Assert.Single(host.Requests, r => r.Method == "POST" && r.Stream == stream);
            Assert.Equal(id switch { Nrp => "ellm.nrp-nautilus.io", Omnia => "omniakey.com", _ => "openlimits.app" }, sent.Host);
            Assert.Equal(upstream, sent.Path);
            Assert.Equal("Bearer " + Key(id).Value, sent.Headers["Authorization"]);
            Assert.False(sent.Headers.ContainsKey("X-Injected"));
            Assert.Equal(Model, (string?)sent.Body!["model"]);
            Assert.Equal(stream, (bool?)sent.Body["stream"]);
            Assert.True(JsonNode.DeepEquals(options["trace"], sent.Body["trace"]));
            Assert.DoesNotContain("forged", sent.RawBody);
            Assert.Null(sent.Body["providerOptions"]);
            Assert.Null(sent.Body["providerMetadata"]);
            if (route == upstream) Assert.Equal("untouched", (string?)sent.Body["future_wire_field"]);
            if (route == Vercel && id == Limits) Assert.Null(sent.Body["include"]);
            if (upstream == Messages)
            {
                Assert.Equal(GatewayTests.AnthropicVersion.Item2, sent.Headers["anthropic-version"]);
                Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
            }
        }
    }

    [Theory]
    [InlineData(Nrp)]
    [InlineData(Omnia)]
    [InlineData(Limits)]
    public async Task Vercel_tool_history_round_trips_native_fields_without_server_state(string id)
    {
        var responses = id == Limits;
        var history = responses ? "input" : "messages";
        await using var host = await Start(r =>
        {
            if (r.Method == "GET" || r.Body![history]!.AsArray().Count > 1) return FixtureHost.Reply(r);
            if (!responses) return FixtureHost.Sse("""
                {"id":"cc_1","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,
                "delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_1","type":"function","opaque":[null,7],
                "function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}
                """.ReplaceLineEndings(""), "[DONE]");
            const string item = """{"type":"function_call","id":"fc_1","call_id":"call_1","name":"lookup","arguments":"{}","status":"completed","opaque":[null,7]}""";
            return FixtureHost.Sse(
                $$"""{"type":"response.output_item.done","sequence_number":1,"output_index":0,"item":{{item}} }""",
                $$"""{"type":"response.completed","sequence_number":2,"response":{"id":"resp_1","object":"response","model":"vendor/Model","status":"completed","created_at":1,"output":[{{item}}]} }""");
        });
        var request = GatewayTests.Request(Vercel, $"{id}/{Model}", true);
        request["tools"] = JsonNode.Parse("""[{"name":"lookup","description":"Lookup","inputSchema":{"type":"object"}}]""");
        using var first = await host.PostAsync(Vercel, request.ToJsonString(), Key(id));
        var wire = await GatewayTests.Success(first);
        var tool = GatewayTests.Part(wire, "tool-input-available");
        var approval = GatewayTests.Part(wire, "tool-approval-request");
        var result = new JsonObject
        {
            ["type"] = "dynamic-tool", ["state"] = "output-available", ["output"] = "found",
            ["toolCallId"] = tool["toolCallId"]!.DeepClone(), ["toolName"] = tool["toolName"]!.DeepClone(),
            ["input"] = tool["input"]!.DeepClone(), ["callProviderMetadata"] = tool["providerMetadata"]!.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true,
                ["signature"] = approval["signature"]?.DeepClone() }
        };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(result) });
        using var next = await host.PostAsync(Vercel, request.ToJsonString(), Key(id));
        Assert.Contains("hello", await GatewayTests.Success(next));
        var body = host.Requests.Last(r => r.Method == "POST").Body!;
        var turn = body[history]![1]!;
        var call = responses ? turn : turn["tool_calls"]![0]!;
        Assert.Equal("[null,7]", call["opaque"]!.ToJsonString());
        Assert.Equal("call_1", (string?)body[history]![2]![responses ? "call_id" : "tool_call_id"]);
        Assert.Equal("found", (string?)body[history]![2]![responses ? "output" : "content"]);
        Assert.Null(body["previous_response_id"]);
    }

    [Theory]
    [InlineData(Nrp)]
    [InlineData(Omnia)]
    [InlineData(Limits)]
    public async Task Inference_requires_the_selected_key_and_does_not_retry_rejected_requests(string id)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"error":{"code":"invalid_setting","message":"Unsupported value"}}
            """, HttpStatusCode.BadRequest));
        var request = GatewayTests.Request(Chat, $"{id}/{Model}", false).ToJsonString();
        using var missing = await host.PostAsync(Chat, request, Key(id == Nrp ? Omnia : Nrp));
        Assert.False(missing.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var rejected = await host.PostAsync(Chat, request, Key(id));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("Unsupported value", await rejected.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }
}
