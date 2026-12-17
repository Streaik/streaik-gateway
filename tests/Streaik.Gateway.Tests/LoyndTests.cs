using System.Text.Json.Nodes;
using Streaik.Providers.Loynd;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class LoyndTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelDiscoveryUsesLiveTiersAndConcreteIds(bool allowKeyless)
    {
        var concrete = "DeepSeek-V4.1-Flash-1017";
        await using var host = await Start(upstream =>
        {
            Assert.Equal("GET", upstream.Method);
            Assert.Equal("api.loynd.no", upstream.Host);
            Assert.Equal("/v1/models", upstream.Path);
            Assert.Equal(allowKeyless ? null : "Bearer fixture-key", upstream.Headers.GetValueOrDefault("Authorization"));
            return FixtureHost.Json($$$"""
                {"object":"list","data":[{"id":"medium","kind":"tier","available":true,"resolves_to":"{{{concrete}}}","context_length":1048576},
                    {"id":"{{{concrete}}}","kind":"model","max_completion_tokens":262144,"pricing":{"currency":"EUR","input_per_million":0.35}},
                    {"id":"not-available","available":false},{"id":"loynd-lite"}]}
                """);
        }, allowKeyless);

        if (!allowKeyless)
        {
            using var anonymous = await host.GetAsync("/v1/models", ("Authorization", "Bearer unbound"));
            Assert.Empty(JsonNode.Parse(await anonymous.Content.ReadAsStringAsync())!["data"]!.AsArray());
            Assert.Empty(host.Requests);
        }
        using var result = allowKeyless ? await host.GetAsync("/v1/models")
            : await host.GetAsync("/v1/models", ("x-loynd-key", "fixture-key"));
        result.EnsureSuccessStatusCode();
        var models = JsonNode.Parse(await result.Content.ReadAsStringAsync())!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => model!);
        Assert.Equal(2, models.Count);
        Assert.Equal(1048576, (int?)models["loynd/medium"]["context_window"]);
        Assert.Equal(262144, (int?)models[$"loynd/{concrete}"]["max_tokens"]);
        Assert.Null(models[$"loynd/{concrete}"]["pricing"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatCompletionsPreservesNativeFieldsAndHeaders(bool stream)
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"loynd/eco","messages":[{"role":"user","content":"Hei"}],"stream":{{(stream ? "true" : "false")}},
             "system":"Keep it short.","memory":["One"],"identity":"","use_profile":false,"search":false,
             "conversation_id":"previous","max_completion_tokens":257}
            """, ("Authorization", "Bearer fixture-key"), ("X-Loynd-Storage-Key", "fixture-storage-key"));
        response.EnsureSuccessStatusCode();
        AssertLoyndHeaders(response);
        var upstream = Assert.Single(host.Requests, req => req.Method == "POST");
        AssertChatRoute(upstream, "eco", stream);
        Assert.Equal("fixture-storage-key", upstream.Headers["X-Loynd-Storage-Key"]);
        var request = upstream.Body!.AsObject();
        Assert.Equal("Keep it short.", (string?)request["system"]);
        Assert.Equal("One", (string?)request["memory"]![0]);
        Assert.Equal("", (string?)request["identity"]);
        Assert.False((bool?)request["search"]);
        Assert.False((bool?)request["use_profile"]);
        Assert.Equal(257, (int?)request["max_tokens"]);
        Assert.False(request.ContainsKey("max_completion_tokens"));
        Assert.Equal("previous", (string?)request["conversation_id"]);
        Assert.False(request.ContainsKey("store"));

        var body = await response.Content.ReadAsStringAsync();
        if (stream)
        {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            var frames = Frames(body);
            Assert.Equal("loynd/eco", (string?)frames[0]["model"]);
            Assert.Equal("https://example.org/", (string?)frames[0]["choices"]![0]!["delta"]!["sources"]![0]!["url"]);
            Assert.Equal("thought", (string?)frames[1]["choices"]![0]!["delta"]!["reasoning_content"]);
            Assert.Equal("Hei!", (string?)frames[2]["choices"]![0]!["delta"]!["content"]);
            Assert.Equal(5, (int?)frames.Last()["usage"]!["total_tokens"]);
            Assert.Equal(0.001m, (decimal?)frames.Last()["usage"]!["cost_nok"]);
        }
        else
        {
            var result = JsonNode.Parse(body)!;
            Assert.Equal("loynd/eco", (string?)result["model"]);
            var message = result["choices"]![0]!["message"]!;
            Assert.Equal("Hei!", (string?)message["content"]);
            Assert.Equal("https://example.org/", (string?)message["sources"]![0]!["url"]);
            Assert.Equal("NOK", (string?)result["usage"]!["currency"]);
            Assert.Equal(0.001m, (decimal?)result["usage"]!["cost_nok"]);
        }
        Assert.DoesNotContain("fixture-storage-key", body);
    }

    [Fact]
    public async Task VercelChatPreservesNativeOptionsAndReturnsReasoningSeparately()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/api/chat", """
            {"model":"loynd/DeepSeek-V4.1-Flash-1017","maxOutputTokens":322,
             "messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"Hei"}]}],
             "providerMetadata":{"loynd":{"identity":null,"conversation_id":"previous"}}}
            """, ("x-loynd-key", "fixture-key"));
        response.EnsureSuccessStatusCode();
        AssertLoyndHeaders(response);
        var upstream = Assert.Single(host.Requests, req => req.Method == "POST");
        AssertChatRoute(upstream, "DeepSeek-V4.1-Flash-1017", true);
        var request = upstream.Body!.AsObject();
        Assert.Equal(322, (int?)request["max_tokens"]);
        Assert.Equal("previous", (string?)request["conversation_id"]);
        Assert.True(request.ContainsKey("identity"));
        Assert.Null(request["identity"]);
        Assert.False(request.ContainsKey("search"));
        Assert.False(request.ContainsKey("use_profile"));
        Assert.False(upstream.Headers.ContainsKey("x-loynd-key"));

        var frames = Frames(await response.Content.ReadAsStringAsync());
        Assert.Contains(frames, f => (string?)f["type"] == "reasoning-delta" && (string?)f["delta"] == "thought");
        Assert.Contains(frames, f => (string?)f["type"] == "text-delta" && (string?)f["delta"] == "Hei!");
        var metadata = Assert.Single(frames, f => (string?)f["type"] == "finish")["messageMetadata"]!["providerMetadata"]!["loynd"]!;
        Assert.Equal("conversation-1", (string?)metadata["headers"]!["X-Loynd-Conversation"]);
        Assert.Equal(0.001m, (decimal?)metadata["usage"]!["cost_nok"]);
        Assert.Contains("https://example.org/", metadata["raw"]!["choice_deltas"]!.ToJsonString());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool allowKeyless = false)
        => FixtureHost.StartAsync(reply, services => services.AddLoynd(), additionalHttpClients: ["loynd"],
            configureHost: builder => builder.Configuration["Providers:loynd:AllowKeylessModelListing"] = allowKeyless.ToString());

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request)
    {
        if (request.Path == "/v1/models") return FixtureHost.Json("""{"object":"list","data":[]}""");
        var response = request.Stream ? FixtureHost.Sse(
            """{"id":"chat-1","object":"chat.completion.chunk","model":"eco","choices":[{"index":0,"delta":{"role":"assistant","sources":[{"index":1,"url":"https://example.org/","title":"Example"}]},"finish_reason":null}]}""",
            """{"id":"chat-1","choices":[{"index":0,"delta":{"reasoning_content":"thought"},"finish_reason":null}]}""",
            """{"id":"chat-1","choices":[{"index":0,"delta":{"content":"Hei!"},"finish_reason":null}]}""",
            """{"id":"chat-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"chat-1","choices":[],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5,"currency":"NOK","cost_nok":0.001}}""",
            "[DONE]") : FixtureHost.Json("""
            {"id":"chat-1","object":"chat.completion","created":1786000000,"model":"eco",
             "choices":[{"index":0,"message":{"role":"assistant","content":"Hei!","sources":[{"index":1,"url":"https://example.org/","title":"Example"}]},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5,"currency":"NOK","cost_nok":0.001}}
            """);
        response.Headers.Add("X-Loynd-Model", "Qwen3.8-27B");
        response.Headers.Add("X-Loynd-Location", "eu");
        response.Headers.Add("X-Loynd-Conversation", "conversation-1");
        response.Headers.Add("X-Loynd-Storage-Key", "not-for-forwarding");
        return response;
    }

    private static void AssertChatRoute(FixtureHost.UpstreamRequest request, string model, bool stream)
    {
        Assert.Equal("api.loynd.no", request.Host);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.Equal("Bearer fixture-key", request.Headers["Authorization"]);
        Assert.Equal(model, (string?)request.Body!["model"]);
        Assert.Equal(stream, (bool?)request.Body!["stream"]);
    }

    private static void AssertLoyndHeaders(HttpResponseMessage response)
    {
        Assert.Equal("Qwen3.8-27B", Assert.Single(response.Headers.GetValues("X-Loynd-Model")));
        Assert.Equal("eu", Assert.Single(response.Headers.GetValues("X-Loynd-Location")));
        Assert.Equal("conversation-1", Assert.Single(response.Headers.GetValues("X-Loynd-Conversation")));
        Assert.False(response.Headers.Contains("X-Loynd-Storage-Key"));
    }

    private static JsonNode[] Frames(string sse)
    {
        var events = sse.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => line[6..].TrimEnd()).ToArray();
        Assert.Equal("[DONE]", events.Last());
        return events[..^1].Select(frame => JsonNode.Parse(frame)!).ToArray();
    }
}
