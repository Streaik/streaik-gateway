using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class BlockRunCondenseChatAgDevTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Run = "/v0.1/agents/report/runs", Status = Run + "/run-1", Events = Status + "/events?limit=100&offset=0";
    private const string Native = """{"nested":[null,0,false,{"empty":[]}]}""";
    private static readonly (string, string) BlockRun = ("X-BlockRun-Key", "block-fixture"), Condense = ("X-CondenseChat-Key", "proxy-fixture"),
        OpenAI = ("X-OpenAI-Key", "openai-fixture"), Anthropic = ("X-Anthropic-Key", "anthropic-fixture"), AgDev = ("X-AgDev-Key", "agdev-fixture");

    [Fact]
    public async Task Models_are_key_gated_and_keep_native_ids_and_capability_metadata()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("blockrun.ai", "/api/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/chat","pricing":{"input":1.5,"output":2.5}}]}"""),
            ("api.openai.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"gpt-4.1","object":"model"},{"id":"text-embedding-3-small","object":"model"},{"id":"gpt-4o-audio-preview","object":"model"}]}"""),
            ("api.anthropic.com", "/v1/models?limit=1000&lifecycle%5B%5D=active") => FixtureHost.Json("""{"data":[{"id":"claude-fixture","type":"model","display_name":"Claude Fixture","lifecycle":"active"}],"has_more":false}"""),
            ("api.ag.dev", "/v0.1/agents") => FixtureHost.Json("""[{"id":"report","name":"Report","hasChanges":true,"isPublished":true,"createdAt":"2026-01-01T00:00:00Z"}]"""),
            ("api.openai.com" or "api.anthropic.com", _) => FixtureHost.Json("{}", HttpStatusCode.NotFound), // Optional managed-agent listings.
            _ => throw new InvalidOperationException(request.Host + request.Path)
        });
        using var unauthenticated = await host.GetAsync("/v1/models");
        var unauthenticatedBody = await GatewayTests.Success(unauthenticated);
        Assert.DoesNotContain("agdev/report", unauthenticatedBody);
        Assert.DoesNotContain("blockrun/", unauthenticatedBody);
        Assert.DoesNotContain("condensechat/", unauthenticatedBody);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", BlockRun, Condense, OpenAI, Anthropic, AgDev);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => model!["id"]!.GetValue<string>());
        Assert.Equal(0.0000015m, (decimal)models["blockrun/vendor/chat"]!["pricing"]!["input"]!);
        Assert.Equal(0.0000025m, (decimal)models["blockrun/vendor/chat"]!["pricing"]!["output"]!);
        Assert.Equal("language", (string?)models["blockrun/vendor/chat"]!["type"]);
        Assert.Equal("language", (string?)models["condensechat/openai/gpt-4.1"]!["type"]);
        Assert.Equal("Claude Fixture", (string?)models["condensechat/anthropic/claude-fixture"]!["name"]);
        Assert.DoesNotContain("condensechat/openai/text-embedding-3-small", models.Keys);
        Assert.DoesNotContain("condensechat/openai/gpt-4o-audio-preview", models.Keys);
        Assert.Contains("agent", models["agdev/report"]!["tags"]!.AsArray().Select(x => (string?)x));
        Assert.Contains("Published (unpublished changes)", (string?)models["agdev/report"]!["description"]);
        Assert.All(host.Requests.Where(request => request.Host == "blockrun.ai"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal("agdev-fixture", Assert.Single(host.Requests, request => request.Host == "api.ag.dev").Headers["X-API-Key"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task BlockRun_uses_chat_transport_and_keeps_native_json(string route, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        var input = WithOptions(route, "blockrun/vendor/chat", "blockrun", stream);
        using var response = await host.PostAsync(route, input.ToJsonString(), BlockRun);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        var upstream = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(("blockrun.ai", "/api/v1/chat/completions"), (upstream.Host, upstream.Path));
        Assert.Equal("Bearer block-fixture", upstream.Headers["Authorization"]);
        AssertNative(upstream, "vendor/chat", stream);
    }

    [Theory]
    [InlineData(Chat, "openai", Chat, false)]
    [InlineData(Responses, "openai", Responses, true)]
    [InlineData(Messages, "anthropic", Messages, false)]
    [InlineData(Responses, "anthropic", Messages, true)]
    [InlineData(Chat, "anthropic", Messages, true)]
    [InlineData(Messages, "openai", Responses, false)]
    [InlineData(Vercel, "openai", Responses, true)]
    [InlineData(Vercel, "anthropic", Messages, true)]
    public async Task CondenseChat_routes_by_model_family_and_does_not_mix_credentials(string route, string family, string protocol, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = protocol }));
        var input = WithOptions(route, $"condensechat/{family}/native-model", "condensechat", stream);
        using var response = await host.PostAsync(route, input.ToJsonString(), Condense, OpenAI, Anthropic,
            ("anthropic-beta", "fixture-beta"), ("X-Condense-Auth-Token", "untrusted"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        if (family == "anthropic") Assert.Contains("future_content", output);
        else if (route != Vercel) Assert.Contains("future_response", output);
        var native = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(("api.condense.chat", $"/{family}{protocol}"), (native.Host, native.Path));
        Assert.Equal("proxy-fixture", native.Headers["X-Condense-Auth-Token"]);
        if (family == "openai")
        {
            Assert.Equal("Bearer openai-fixture", native.Headers["Authorization"]);
            Assert.False(native.Headers.ContainsKey("x-api-key"));
            Assert.False(native.Headers.ContainsKey("anthropic-beta"));
        }
        else
        {
            Assert.Equal("anthropic-fixture", native.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", native.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", native.Headers["anthropic-beta"]);
            Assert.False(native.Headers.ContainsKey("Authorization"));
        }
        AssertNative(native, "native-model", stream);
    }

    [Fact]
    public async Task CondenseChat_rejects_missing_upstream_credentials_without_sending_a_request()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        using var response = await host.PostAsync(Responses, """{"model":"condensechat/openai/gpt-4.1","input":"hi"}""", Condense, Anthropic);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task AgDev_polls_once_and_preserves_the_document_and_native_payloads(string route, bool stream)
    {
        var eventReads = 0;
        await using var host = await Start(request => request.Path switch
        {
            Run => FixtureHost.Json("""{"id":"run-1","agentId":"report","status":"pending"}"""),
            Status => FixtureHost.Json("""{"id":"run-1","agentId":"report","status":"done","resultType":"document","resultData":{"result":"agent report","sources":[{"url":"https://example.test/report","title":"Report","extra":5}]},"native":[false,null,0]}"""),
            Events when Interlocked.Increment(ref eventReads) == 1 => FixtureHost.Json("""[{"id":"event-1","opaque":[null,false]}]"""),
            Events => FixtureHost.Json("""[{"id":"event-1","opaque":[null,0]}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var input = Request(route, "agdev/report", stream, """{"topic":"report","override":null}""");
        var options = JsonNode.Parse("""{"override":true,"native":{"unknown":[null,0,false]},"gateway":{"poll_seconds":0.01,"wait_seconds":2}}""");
        SetOptions(input, route, "agdev", options);
        using var response = await host.PostAsync(route, input.ToJsonString(), AgDev);
        var output = await GatewayTests.Success(response);
        Assert.Contains("agent report", output);
        Assert.Contains("opaque", output);
        Assert.Contains("https://example.test/report", output);
        Assert.Contains("agdev_run", output);
        if (route == Vercel)
            Assert.Contains(GatewayTests.ProviderProgress(output, "agdev"), part => part["events"] is JsonArray { Count: > 0 });
        var upstream = host.Requests.ToArray();
        Assert.Equal(new[] { Run, Events, Status, Events }, upstream.Select(r => r.Path));
        Assert.All(upstream, request => Assert.Equal("agdev-fixture", request.Headers["X-API-Key"]));
        Assert.Equal("POST", upstream[0].Method);
        Assert.Equal("report", (string?)upstream[0].Body!["topic"]);
        Assert.True(upstream[0].Body!.AsObject().ContainsKey("override"));
        Assert.Null(upstream[0].Body!["override"]);
        Assert.False(upstream[0].Body!.AsObject().ContainsKey("gateway"));
        Assert.True(JsonNode.DeepEquals(options!["native"], upstream[0].Body!["native"]));
    }

    [Fact]
    public async Task AgDev_zero_wait_reports_an_incomplete_snapshot_without_polling_or_retrying_the_start()
    {
        await using var host = await Start(request => request.Path == Run
            ? FixtureHost.Json("""{"id":"run-1","agentId":"report","status":"running"}""")
            : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync(Responses,
            """{"model":"agdev/report","input":"{}","agdev":{"gateway":{"wait_seconds":0,"include_events":false}}}""", AgDev);
        var result = await Body(response);
        Assert.Equal("incomplete", (string?)result["status"]);
        Assert.True((bool)result["providerMetadata"]!["agdev"]!["wait_timed_out"]!);
        Assert.Equal(Run, Assert.Single(host.Requests).Path);

        using var badInput = await host.PostAsync(Responses, """{"model":"agdev/report","input":"[1,2]"}""", AgDev);
        Assert.Equal(HttpStatusCode.BadRequest, badInput.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AgDev_retries_a_rate_limited_status_read_but_not_the_start_and_keeps_the_native_failure()
    {
        var statusReads = 0;
        await using var host = await Start(request => request.Path switch
        {
            Run => FixtureHost.Json("""{"id":"run-1","agentId":"report","status":"running"}"""),
            Status when Interlocked.Increment(ref statusReads) == 1 => RateLimited(),
            Status => FixtureHost.Json("""{"id":"run-1","agentId":"report","status":"error","error":{"message":"Report failed","details":[null,0,false]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses,
            """{"model":"agdev/report","input":"{}","agdev":{"gateway":{"poll_seconds":0.01,"wait_seconds":5,"include_events":false}}}""", AgDev);
        var body = await Body(response);
        Assert.Equal("failed", (string?)body["status"]);
        Assert.Equal("agdev_run_failed", (string?)body["error"]!["code"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,0,false]"), body["providerMetadata"]!["agdev"]!["raw"]!["error"]!["details"]));
        Assert.Equal(new[] { Run, Status, Status }, host.Requests.Select(r => r.Path));

        static HttpResponseMessage RateLimited()
        {
            var response = FixtureHost.Json("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.Zero);
            return response;
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddBlockRun().AddCondenseChat().AddAgDev(),
            additionalHttpClients: ["blockrun", "condensechat", "agdev"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static JsonObject Request(string route, string model, bool stream, string text)
    {
        var input = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (route == Responses) input["input"] = text;
        else if (route == Vercel)
            input["messages"] = new JsonArray(new JsonObject { ["id"] = "user", ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) });
        else input["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text });
        if (route == Messages) input["max_tokens"] = 32;
        return input;
    }

    private static JsonObject WithOptions(string route, string model, string provider, bool stream)
    {
        var input = Request(route, model, stream, "hello");
        SetOptions(input, route, provider, new JsonObject { ["native"] = JsonNode.Parse(Native), ["model"] = "untrusted", ["stream"] = !stream });
        return input;
    }

    private static void SetOptions(JsonObject input, string route, string provider, JsonNode? options)
    {
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = options };
        else input[provider] = options;
    }

    private static void AssertNative(FixtureHost.UpstreamRequest upstream, string model, bool stream)
    {
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal(stream, (bool?)upstream.Body!["stream"] ?? false);
        Assert.Equal(model, (string?)upstream.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream.Body!["native"]));
    }
}
