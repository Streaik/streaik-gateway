using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class BespokeLabsTests
{
    private static readonly (string, string) BespokeLabs = ("X-BespokeLabs-Key", "bespoke-key");

    [Fact]
    public async Task Discovery_uses_provider_auth_and_preserves_native_model_ids()
    {
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Reply(request),
            akumiClarifaiBespokeLabs: true);

        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        using var response = await host.GetAsync("/v1/models", BespokeLabs);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(item => item!["id"]!.GetValue<string>());

        Assert.Equal(3, models.Keys.Count(id => id.StartsWith("bespokelabs/", StringComparison.Ordinal)));
        Assert.Equal("decision", (string?)models["bespokelabs/nimble-v4-max"]!["type"]);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task BespokeLabs_sdk_keeps_raw_json_and_falls_back_only_on_not_found()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path == "/v1/systemone"
            ? FixtureHost.Json("{}", HttpStatusCode.NotFound)
            : WithHeaders(FixtureHost.Json("""
                {"model":"nimble-v4-max","answers":{"eligible":{"type":"noul","noul":0.85,"native_options":{"raw":true}},
                  "rating":{"type":"score","score":0.25,"confidence":0.75,"probabilities":{"0":0.75,"1":0.25},"legend":{"0":"low","1":"high"}}},
                  "usage":{"input_tokens":2,"output_tokens":4},"diagnostics":{"trace":["x"]}}
                """)), akumiClarifaiBespokeLabs: true);
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"bespokelabs/nimble-v4-max","state":[{"type":"json","value":{"key":"value"}}],"questions":{
                "eligible":{"type":"boolean","criteria":{"true":"yes","false":"no"}},
                "rating":{"type":"score","instructions":"evaluate","criteria":["low","high"]}}}
            """, BespokeLabs);
        var result = await Json(response);
        Assert.Equal(.85, (double?)result["answers"]!["eligible"]!["probability"]);
        Assert.Equal(.25, (double?)result["answers"]!["rating"]!["score"]);
        Assert.True((bool?)result["providerMetadata"]!["bespokelabs"]!["answers"]!["eligible"]!["native_options"]!["raw"]);
        Assert.Equal("request-fixture", (string?)result["response"]!["id"]);
        Assert.Null(result["response"]!["headers"]!["x-private"]);
        Assert.Collection(host.Requests, first => Check(first, "api.bespokelabs.ai", "/v1/systemone", "Bearer bespoke-key"),
            second => Check(second, "api.bespokelabs.ai", "/v1/nimble/systemone", "Bearer bespoke-key"));
        Assert.Equal(host.Requests.First().RawBody, host.Requests.Last().RawBody);
        var body = host.Requests.First().Body!;
        Assert.Equal("value", (string?)body["state"]!["key"]);
        Assert.Equal("yes", (string?)body["questions"]!["eligible"]!["criteria"]!["true"]);
        Assert.Null(body["questions"]!["eligible"]!["instructions"]);
    }

    [Fact]
    public async Task BespokeLabs_openai_keeps_ordered_answers_and_preserves_choice_value_types()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"model":"nimble-latest","answers":{
              "question-1":{"type":"choice","choice":"option-1","confidence":0.8,"probabilities":{"option-0":0.2,"option-1":0.8}},
              "question-0":{"type":"noul","noul":0.25}},"usage":{"input_tokens":2,"output_tokens":1},"diagnostics":{"raw":[true]}}
            """), akumiClarifaiBespokeLabs: true);
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"bespokelabs/nimble-latest","input":"an example","questions":[
              {"type":"predicate","name":"first","instructions":"check it"},
              {"type":"choice","name":"second","instructions":"choose","choices":[{"value":"true","description":"text"},{"value":true,"description":"boolean"}]}]}
            """, BespokeLabs);
        var result = await Json(response);
        Assert.Equal("first", (string?)result["answers"]![0]!["name"]);
        Assert.True((bool?)result["answers"]![1]!["choice"]);
        Assert.Equal("true", (string?)result["answers"]![1]!["probabilities"]![0]!["value"]);
        Assert.True((bool?)result["providerMetadata"]!["bespokelabs"]!["diagnostics"]!["raw"]![0]);
        Assert.Equal(3, (int?)result["usage"]!["total_tokens"]);
        var request = Assert.Single(host.Requests);
        Check(request, "api.bespokelabs.ai", "/v1/systemone", "Bearer bespoke-key");
        Assert.Equal("boolean", (string?)request.Body!["questions"]!["question-1"]!["criteria"]!["option-1"]);
    }

    [Fact]
    public async Task BespokeLabs_does_not_retry_non_404_or_send_unsupported_options()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("{}", HttpStatusCode.InternalServerError),
            akumiClarifaiBespokeLabs: true);
        const string body = """
            {"model":"bespokelabs/nimble-latest","input":"text","questions":[{"type":"predicate","instructions":"check it"}]}
            """;
        using var invalid = await host.PostAsync("/v1/decisions", body.Insert(1, "\"prompt_cache_key\":\"not-supported\","), BespokeLabs);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var upstreamFailure = await host.PostAsync("/v1/decisions", body, BespokeLabs);
        Assert.False(upstreamFailure.IsSuccessStatusCode);
        Assert.Equal("/v1/systemone", Assert.Single(host.Requests).Path);
    }

    private static HttpResponseMessage WithHeaders(HttpResponseMessage response)
    {
        response.Headers.Add("x-request-id", "request-fixture");
        response.Headers.Add("x-private", "not-safe-metadata");
        return response;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonNode.Parse(body)!;
    }

    private static void Check(FixtureHost.UpstreamRequest request, string host, string path, string authorization)
    {
        Assert.Equal(host, request.Host);
        Assert.Equal(path, request.Path);
        Assert.Equal(authorization, request.Headers.GetValueOrDefault("Authorization"));
    }
}