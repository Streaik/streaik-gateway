using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class MistralModelAliasTests
{
    private static readonly (string, string) Key = ("X-Mistral-Key", "fixture-mistral");
    private const string Dashed = "mistral-medium-3-5";
    private const string Dotted = "mistral-medium-3.5";
    private const string MediumLatest = "mistral-medium-latest";
    private const string UnpricedUpstream = "fixture-unpriced-response-id";

    [Theory]
    [InlineData(Dashed, Dotted, true, Dashed)]
    [InlineData(Dotted, Dashed, true, Dashed)]
    [InlineData(Dotted, Dashed, false, Dotted)]
    [InlineData(Dotted, null, false, Dotted)]
    [InlineData(Dashed, null, false, Dashed)]
    public async Task ModelsListOneUnpricedMedium35WithoutMergingUnrelatedIds(string first, string? second, bool secondActive, string expected)
    {
        var catalog = new JsonArray(ModelRow(first), ModelRow("mistral-medium-3.6"), ModelRow("mistral-medium-3-6"));
        if (second is not null) catalog.Add(ModelRow(second, secondActive));
        var data = await ListModelsAsync(catalog);
        var rows = data.ToDictionary(row => row!["id"]!.GetValue<string>(), row => row!);
        Assert.Equal(3, rows.Count);
        var model = rows[$"mistral/{expected}"];
        Assert.Equal(MediumLatest, (string?)model["name"]);
        Assert.Equal(262144, (int?)model["context_window"]);
        Assert.Null(model["pricing"]);
        Assert.Null(rows["mistral/mistral-medium-3.6"]["pricing"]);
        Assert.Null(rows["mistral/mistral-medium-3-6"]["pricing"]);
    }

    [Fact]
    public async Task ModelsListPricingForMediumLatest()
    {
        var model = Assert.Single(await ListModelsAsync(new JsonArray(ModelRow(MediumLatest))));
        Assert.NotNull(model);
        Assert.Equal($"mistral/{MediumLatest}", (string?)model["id"]);
        Assert.Equal(0.00000127m, (decimal?)model["pricing"]?["input"]);
        Assert.Equal(0.00000638m, (decimal?)model["pricing"]?["output"]);
    }

    [Theory]
    [InlineData(Dashed, Dotted)]
    [InlineData(Dotted, UnpricedUpstream)]
    public async Task ChatKeepsRequestedMedium35IdWithoutEstimatingCost(string requested, string upstream)
    {
        var body = await CompleteChatAsync(requested, upstream);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task ChatEstimatesMediumLatestCostWhenUpstreamModelIsUnpriced()
    {
        var body = await CompleteChatAsync(MediumLatest, UnpricedUpstream);
        Assert.Equal(0.00001784m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
    }

    private static async Task<JsonArray> ListModelsAsync(JsonArray models)
    {
        var payload = new JsonObject { ["data"] = models }.ToJsonString();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.mistral.ai", "/v1/models"), (request.Host, request.Path));
            return FixtureHost.Json(payload);
        }, mistral: true);

        using var response = await host.GetAsync("/v1/models", Key);
        return JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
    }

    private static async Task<JsonNode> CompleteChatAsync(string requested, string upstream)
    {
        const string endpoint = "/v1/chat/completions";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.mistral.ai", endpoint), (request.Host, request.Path));
            Assert.Equal(requested, (string?)request.Body!["model"]);
            return FixtureHost.Json($$$"""
                {"id":"chat_fixture","object":"chat.completion","created":1,"model":"{{{upstream}}}",
                 "choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}
                """);
        }, mistral: true);

        using var response = await host.PostAsync(endpoint, $$"""
            {"model":"mistral/{{requested}}","messages":[{"role":"user","content":"hi"}]}
            """, Key);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal($"mistral/{requested}", (string?)body["model"]);
        Assert.Single(host.Requests);
        return body;
    }

    private static JsonObject ModelRow(string id, bool active = true) => new()
    {
        ["id"] = id, ["name"] = MediumLatest, ["max_context_length"] = 262144, ["active"] = active
    };
}
