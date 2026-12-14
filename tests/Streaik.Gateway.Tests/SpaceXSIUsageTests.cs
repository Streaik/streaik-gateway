using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class SpaceXSIUsageTests
{
    private const string Model = "spacexsi/grok-4.7";
    private const string NativeModel = "grok-4.7";
    private const string Completions = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string ApiChat = "/api/chat";
    private const string ResponseUsage = """
        {"input_tokens":32,"output_tokens":9,"total_tokens":151,"input_tokens_details":{"cached_tokens":8},
        "output_tokens_details":{"reasoning_tokens":110},"cost_in_usd_ticks":12345678,"cost_in_nano_usd":9000000}
        """;
    private const string ChatUsage = """
        {"prompt_tokens":32,"completion_tokens":9,"total_tokens":151,"prompt_tokens_details":{"cached_tokens":8},
        "completion_tokens_details":{"reasoning_tokens":110},"cost_in_nano_usd":1234567}
        """;
    private static readonly (string, string) Key = ("X-SpaceXSI-Key", "fixture");

    [Theory]
    [InlineData(ApiChat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task Responses_route_preserves_reported_counts_and_cost(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(_ => Response(stream, ResponseUsage), liveProviders: true);
        var request = GatewayTests.Request(route, Model, stream);
        if (route == ApiChat) request["providerMetadata"] = JsonNode.Parse("""{"spacexsi":{"service_tier":"priority"}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("api.x.ai", upstream.Host);
        Assert.Equal(Responses, upstream.Path);
        Assert.Equal("Bearer fixture", upstream.Headers["Authorization"]);
        Assert.Equal(NativeModel, (string?)upstream.Body!["model"]);
        Assert.False((bool?)upstream.Body["store"]);
        Assert.Equal(stream, (bool?)upstream.Body["stream"]);

        if (route == ApiChat)
        {
            Assert.Equal("priority", (string?)upstream.Body["service_tier"]);
            Assert.Null(upstream.Body["providerMetadata"]);
            Assert.Equal("hello", (string?)upstream.Body["input"]![0]!["content"]![0]!["text"]);
            Assert.Equal("answer", (string?)GatewayTests.Part(wire, "text-delta")["delta"]);
            var finish = GatewayTests.Part(wire, "finish")["messageMetadata"]!;
            Assert.Equal(32, (int?)finish["usage"]!["promptTokens"]);
            Assert.Equal(9, (int?)finish["usage"]!["completionTokens"]);
            Assert.Equal(151, (int?)finish["usage"]!["totalTokens"]);
            AssertTokens(finish["providerMetadata"]!["spacexsi"]!["usage"]!);
            AssertCost(finish["providerMetadata"], 0.0012345678m);
        }
        else if (route == Messages)
        {
            var result = stream ? GatewayTests.Part(wire, "message_delta") : JsonNode.Parse(wire)!;
            var usage = result["usage"]!;
            Assert.Equal(24, (int?)usage["input_tokens"]); // Messages counts uncached input separately.
            Assert.Equal(8, (int?)usage["cache_read_input_tokens"]);
            Assert.Equal(9, (int?)usage["output_tokens"]);
            Assert.Equal(110, (int?)usage["output_tokens_details"]!["thinking_tokens"]);
            var metadata = (stream ? GatewayTests.Part(wire, "message_stop") : result)["metadata"]!;
            AssertTokens(metadata["spacexsi"]!["usage"]!);
            AssertCost(metadata, 0.0012345678m);
        }
        else
        {
            var result = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            AssertTokens(result["usage"]!);
            AssertCost(result["metadata"], 0.0012345678m);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Chat_completions_keeps_its_native_route_and_requests_stream_usage_by_default(bool stream, bool? includeUsage)
    {
        await using var host = await FixtureHost.StartAsync(_ => stream
            ? includeUsage == false ? FixtureHost.Sse(ChatChunk()) : FixtureHost.Sse(ChatChunk(), ChatChunk(ChatUsage))
            : FixtureHost.Json($$$"""
                {"id":"chat-1","object":"chat.completion","created":1,"model":"grok-4.7","choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"usage":{{{Compact(ChatUsage)}}}}
                """), liveProviders: true);
        var request = GatewayTests.Request(Completions, Model, stream);
        if (includeUsage is { } include) request["stream_options"] = new JsonObject { ["include_usage"] = include };
        using var response = await host.PostAsync(Completions, request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(Completions, upstream.Path);
        Assert.Equal(NativeModel, (string?)upstream.Body!["model"]);
        if (stream) Assert.Equal(includeUsage ?? true, (bool?)upstream.Body["stream_options"]!["include_usage"]);
        var frames = stream ? GatewayTests.StreamParts(wire).ToArray() : [JsonNode.Parse(wire)!];
        if (includeUsage == false)
        {
            Assert.All(frames, frame => Assert.Null(frame["usage"]));
            Assert.All(frames, frame => Assert.Null(frame["metadata"]?["gateway"]?["cost"]));
            return;
        }
        var priced = Assert.Single(frames, frame => frame["usage"] is not null);
        var usage = priced["usage"]!;
        Assert.Equal(32, (int?)usage["prompt_tokens"]);
        Assert.Equal(9, (int?)usage["completion_tokens"]);
        Assert.Equal(151, (int?)usage["total_tokens"]);
        Assert.Equal(8, (int?)usage["prompt_tokens_details"]!["cached_tokens"]);
        Assert.Equal(110, (int?)usage["completion_tokens_details"]!["reasoning_tokens"]);
        AssertCost(priced["metadata"], 0.001234567m);
    }

    [Theory]
    [InlineData("""{"cost_in_usd_ticks":0,"cost_in_nano_usd":1000000000}""", 0)]
    [InlineData("""{"cost_in_usd_ticks":null,"cost_in_nano_usd":"1000000000"}""", 1)]
    [InlineData("""{"cost_in_usd_ticks":"invalid","cost_in_nano_usd":2000000000}""", 2)]
    [InlineData("""{"cost_in_usd_ticks":-1,"cost_in_nano_usd":null}""", null)]
    public async Task Cost_can_be_reported_without_token_counts(string usage, int? cost)
    {
        await using var host = await FixtureHost.StartAsync(_ => Response(false, usage), liveProviders: true);
        using var response = await host.PostAsync(Responses, GatewayTests.Request(Responses, Model, false).ToJsonString(), Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Null(result["usage"]!["input_tokens"]);
        Assert.Null(result["usage"]!["output_tokens"]);
        Assert.Null(result["usage"]!["total_tokens"]);
        if (cost is { } amount) AssertCost(result["metadata"], amount);
        else Assert.Null(result["metadata"]?["gateway"]);
    }

    private static void AssertTokens(JsonNode usage)
    {
        Assert.Equal(32, (int?)usage["input_tokens"]);
        Assert.Equal(9, (int?)usage["output_tokens"]);
        Assert.Equal(151, (int?)usage["total_tokens"]);
        Assert.Equal(8, (int?)usage["input_tokens_details"]!["cached_tokens"]);
        Assert.Equal(110, (int?)usage["output_tokens_details"]!["reasoning_tokens"]);
    }

    private static void AssertCost(JsonNode? metadata, decimal expected)
    {
        var gateway = metadata!["gateway"]!;
        Assert.Equal(expected, gateway["cost"]!.GetValue<decimal>());
        Assert.Null(gateway["currency"]);
    }

    private static string Compact(string json) => JsonNode.Parse(json)!.ToJsonString();

    private static string ChatChunk(string? usage = null) => usage is null
        ? """{"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"grok-4.7","choices":[{"index":0,"delta":{"content":"answer"},"finish_reason":"stop"}]}"""
        : $$$"""{"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"grok-4.7","choices":[],"usage":{{{Compact(usage)}}}}""";

    private static HttpResponseMessage Response(bool stream, string usage)
    {
        var completed = $$$"""
            {"id":"resp-1","object":"response","created_at":1,"model":"grok-4.7","status":"completed","output":[{"type":"message","id":"msg-1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"answer","annotations":[]}]}],"usage":{{{Compact(usage)}}}}
            """;
        return stream ? FixtureHost.Sse(
            """{"type":"response.created","sequence_number":0,"response":{"id":"resp-1","model":"grok-4.7","status":"in_progress","created_at":1,"output":[],"usage":null}}""",
            """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg-1","output_index":0,"content_index":0,"delta":"answer"}""",
            $$$"""{"type":"response.completed","sequence_number":2,"response":{{{completed}}}}""") : FixtureHost.Json(completed);
    }
}
