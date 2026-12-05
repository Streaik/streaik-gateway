using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class MistralModelAliasTests
{
    private static readonly (string, string) Key = ("X-Mistral-Key", "fixture-mistral");
    private const string Dashed = "mistral-medium-3-5";
    private const string Dotted = "mistral-medium-3.5";

    [Theory]
    [InlineData(Dashed, Dotted, true, Dashed)]
    [InlineData(Dotted, Dashed, true, Dashed)]
    [InlineData(Dotted, Dashed, false, Dotted)]
    [InlineData(Dotted, null, false, Dotted)]
    [InlineData(Dashed, null, false, Dashed)]
    public async Task ModelsListOnePricedMedium35WithoutMergingUnrelatedIds(string first, string? second, bool secondActive, string expected)
    {
        var catalog = new JsonArray(ModelRow(first), ModelRow("mistral-medium-3.6"), ModelRow("mistral-medium-3-6"));
        if (second is not null) catalog.Add(ModelRow(second, secondActive));
        var payload = new JsonObject { ["data"] = catalog }.ToJsonString();
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.mistral.ai", "/v1/models"), (request.Host, request.Path));
            return FixtureHost.Json(payload);
        }, mistral: true);

        using var response = await host.GetAsync("/v1/models", Key);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var rows = data.ToDictionary(row => row!["id"]!.GetValue<string>(), row => row!);
        Assert.Equal(3, rows.Count);
        var model = rows[$"mistral/{expected}"];
        Assert.Equal("mistral-medium-latest", (string?)model["name"]);
        Assert.Equal(262144, (int?)model["context_window"]);
        Assert.Equal(0.0000015m, (decimal?)model["pricing"]!["input"]);
        Assert.Equal(0.0000075m, (decimal?)model["pricing"]!["output"]);
        Assert.Null(rows["mistral/mistral-medium-3.6"]["pricing"]);
        Assert.Null(rows["mistral/mistral-medium-3-6"]["pricing"]);
    }

    [Theory]
    [InlineData(Dashed, Dotted)]
    [InlineData(Dotted, "fixture-unpriced-response-id")]
    public async Task ChatKeepsRequestedIdAndEstimatesCostForEitherSpelling(string requested, string upstream)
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
        Assert.Equal(0.000021m, (decimal?)body["metadata"]!["gateway"]!["cost"]);
        Assert.Single(host.Requests);
    }

    private static JsonObject ModelRow(string id, bool active = true) => new()
    {
        ["id"] = id, ["name"] = "mistral-medium-latest", ["max_context_length"] = 262144, ["active"] = active
    };
}
