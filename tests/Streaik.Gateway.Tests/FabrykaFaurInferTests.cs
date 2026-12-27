using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class FabrykaFaurInferTests
{
    private static readonly (string, string) FabrykaKey = ("X-Fabryka-Key", "fabryka-fixture");
    private static readonly (string, string) FaurKey = ("X-FaurInfer-Key", "faur-fixture");

    [Fact]
    public async Task Discovery_uses_each_credential_and_keeps_native_model_ids_and_rates()
    {
        await using var host = await Start(request => request switch
        {
            { Host: "fabryka.ai", Path: "/v1/models" } => Json("""
                {"data":[{"id":"bielik-11b-v3.2","owned_by":"Bielik"},{"id":"basal-2.0-max"},{"id":"basal-omni-1.0-ultra"}]}
                """),
            { Host: "inference.compute66.com", Path: "/v1/models" } => Json("""
                {"data":[{"id":"deepseek/deepseek-v4-flash-0731","context_window":1048576,"max_tokens":102400},
                         {"id":"deepseek/deepseek-v4.1-flash-1017"},{"id":"openai/gpt-oss-120b"},
                         {"id":"qwen/qwen3.8-27b"},{"id":"vendor/future-model"}]}
                """),
            _ => throw new InvalidOperationException($"Unexpected upstream call: {request.Host}{request.Path}")
        });

        using var unconfigured = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unconfigured);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", FabrykaKey, FaurKey);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("language", (string?)models["fabryka/bielik-11b-v3.2"]?["type"]);
        Assert.Equal("decision", (string?)models["fabryka/basal-2.0-max"]?["type"]);
        Assert.Equal("decision", (string?)models["fabryka/basal-omni-1.0-ultra"]?["type"]);
        CheckRates("deepseek/deepseek-v4-flash-0731", .12m, .03m, .30m);
        CheckRates("deepseek/deepseek-v4.1-flash-1017", .15m, .01m, .60m);
        CheckRates("openai/gpt-oss-120b", .10m, null, .50m);
        CheckRates("qwen/qwen3.8-27b", .15m, .04m, 2.00m);
        Assert.Equal(1048576, (int?)models["faurinfer/deepseek/deepseek-v4-flash-0731"]?["context_window"]);
        Assert.Null(models["faurinfer/vendor/future-model"]?["pricing"]);
        Assert.Equal(2, host.Requests.Count);
        foreach (var request in host.Requests)
            Assert.Equal($"Bearer {(request.Host == "fabryka.ai" ? FabrykaKey.Item2 : FaurKey.Item2)}", request.Headers["Authorization"]);

        void CheckRates(string id, decimal input, decimal? cacheRead, decimal output)
        {
            var model = models[$"faurinfer/{id}"]!;
            Assert.Equal("language", (string?)model["type"]);
            var pricing = Assert.IsType<JsonObject>(model["pricing"]);
            Assert.Equal(input, RatePerMillion(pricing["input"]!));
            if (cacheRead is { } rate)
                Assert.Equal(rate, RatePerMillion(pricing["input_cache_read"]!));
            else
                Assert.Null(pricing["input_cache_read"]);
            Assert.Equal(output, RatePerMillion(pricing["output"]!));
        }
    }

    [Theory]
    [InlineData("fabryka", "bielik-11b-v3.2", false)]
    [InlineData("fabryka", "bielik-11b-v3.2", true)]
    [InlineData("faurinfer", "vendor/future-model", false)]
    [InlineData("faurinfer", "qwen/qwen3.8-27b", true)]
    public async Task Chat_forwards_native_requests_and_streams_without_catalog_lookup(string provider, string model, bool stream)
    {
        await using var host = await Start(request => request.Stream
            ? Sse($$"""
                {"id":"chat-fixture","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}
                """, "[DONE]")
            : Json($$"""
                {"id":"chat-fixture","object":"chat.completion","created":1,"model":"{{model}}","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_result":{"status":"ok"} }
                """));
        using var response = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"{{provider}}/{{model}}","stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"hello"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"} } }],
             "logprobs":true,"top_logprobs":3,"native_extra":{"value":42} }
            """, FabrykaKey, FaurKey);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains(stream ? "[DONE]" : "native_result", body);

        var upstream = Assert.Single(host.Requests);
        var fabryka = provider == "fabryka";
        Assert.Equal(fabryka ? "fabryka.ai" : "inference.compute66.com", upstream.Host);
        Assert.Equal("/v1/chat/completions", upstream.Path);
        Assert.Equal($"Bearer {(fabryka ? FabrykaKey.Item2 : FaurKey.Item2)}", upstream.Headers["Authorization"]);
        Assert.Equal(model, (string?)upstream.Body?["model"]);
        Assert.Equal("lookup", (string?)upstream.Body?["tools"]?[0]?["function"]?["name"]);
        Assert.Equal(3, (int?)upstream.Body?["top_logprobs"]);
        Assert.Equal(42, (int?)upstream.Body?["native_extra"]?["value"]);
    }

    [Theory]
    [InlineData("basal-2.0-max", "/v1/decisions")]
    [InlineData("basal-2.0-max", "/api/decisions")]
    [InlineData("basal-omni-1.0-ultra", "/v1/decisions")]
    [InlineData("basal-omni-1.0-ultra", "/api/decisions")]
    public async Task Both_Basal_models_use_System_One_on_both_Decisions_routes(string model, string route)
    {
        await using var host = await Start(_ => Json($$"""
            {"id":"decision-fixture","model":"{{model}}","answers":{"route":{"type":"noul","noul":0.75} },
             "usage":{"input_tokens":8,"output_tokens":2},"native_result":{"status":"ok"} }
            """));
        var sdk = route == "/api/decisions";
        using var response = await host.PostAsync(route, sdk ? $$"""
            {"model":"fabryka/{{model}}","state":[{"type":"json","value":{"text":"Needs review"} }],"questions":{"route":{"type":"boolean","instructions":"Route for review?"} } }
            """ : $$"""
            {"model":"fabryka/{{model}}","input":"Needs review","questions":[{"name":"route","type":"predicate","instructions":"Route for review?"}]}
            """, FabrykaKey);
        var body = await Read(response);
        var answer = sdk ? body["answers"]?["route"] : body["answers"]?[0];
        Assert.Equal(.75, (double?)answer?["probability"]);
        Assert.Equal("ok", (string?)body["providerMetadata"]?["fabryka"]?["native_result"]?["status"]);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal("fabryka.ai", upstream.Host);
        Assert.Equal("/v1/systemone", upstream.Path);
        Assert.Equal($"Bearer {FabrykaKey.Item2}", upstream.Headers["Authorization"]);
        Assert.Equal(model, (string?)upstream.Body?["model"]);
        Assert.Equal("Needs review", (string?)(sdk ? upstream.Body?["state"]?["text"] : upstream.Body?["state"]));
        Assert.Equal("noul", (string?)upstream.Body?["questions"]?["route"]?["type"]);
    }

    [Fact]
    public async Task Faur_capability_errors_come_from_the_upstream()
    {
        await using var host = await Start(_ => Json("""
            {"error":{"message":"This model does not accept images","type":"invalid_request_error","code":"unsupported_modality"}}
            """, HttpStatusCode.BadRequest));
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"faurinfer/vendor/future-model","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.test/image.png"}}]}]}
            """, FaurKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("This model does not accept images", await response.Content.ReadAsStringAsync());
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("https://example.test/image.png", (string?)upstream.Body?["messages"]?[0]?["content"]?[0]?["image_url"]?["url"]);
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> upstream)
        => StartAsync(upstream, services => services.AddFabryka().AddFaurInfer(), additionalHttpClients: ["fabryka", "faurinfer"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static decimal RatePerMillion(JsonNode rate)
        => decimal.Parse(rate.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture) * 1_000_000m;
}
