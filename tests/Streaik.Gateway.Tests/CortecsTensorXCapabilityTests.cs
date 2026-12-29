using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.TensorX;

namespace Streaik.Gateway.Tests;

public sealed class CortecsTensorXCapabilityTests
{
    private static readonly (string, string) Cortecs = ("X-Cortecs-Key", "cortecs-fixture");
    private static readonly (string, string) TensorX = ("X-TensorX-Key", "tensorx-fixture");
    private const string ImageResult = """
        {"created":1,"data":[{"b64_json":"AQID","revised_prompt":"native prompt"}],"size":"1024x1024",
         "usage":{"input_tokens":8,"output_tokens":2,"total_tokens":10,"cost":9000,"cost_details":{"routing_fee_cost":450}}}
        """;

    [Fact]
    public async Task Discovery_uses_native_capabilities_and_keeps_model_types_separate()
    {
        await using var host = await StartAsync(request => request.Path switch
        {
            "/v1/models" when request.Host == "api.tensorx.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/classifier"},{"id":"vendor/chat","type":"chat"}]}"""),
            "/v1/model/info" => FixtureHost.Json("""{"data":[{"model_name":"vendor/classifier","model_info":{"mode":"decision"}},{"model_name":"not-listed","model_info":{"mode":"decision"}}]}"""),
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"multi","tags":["Instruct","Image-Gen","Image-Edit","Vision"]}]}"""),
            "/v1/models?tag=Decision" => FixtureHost.Json("""{"data":[{"id":"clef","tags":["Decision"]}]}"""),
            "/v1/models?tag=Rerank" => FixtureHost.Json("""{"data":[{"id":"rank","tags":["Rerank"]}]}"""),
            _ => FixtureHost.Json("""{"data":[]}""")
        });
        using var response = await host.GetAsync("/v1/models", Cortecs, TensorX);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        string?[] Types(string id) => models.Where(model => (string?)model!["id"] == id).Select(model => (string?)model!["type"]).Order().ToArray();
        Assert.Equal(new[] { "image", "language" }, Types("cortecs/multi"));
        Assert.Equal(new[] { "decision" }, Types("cortecs/clef"));
        Assert.Equal(new[] { "reranking" }, Types("cortecs/rank"));
        Assert.Equal(new[] { "decision" }, Types("tensorx/vendor/classifier"));
        Assert.Equal(new[] { "language" }, Types("tensorx/vendor/chat"));
        Assert.Empty(Types("tensorx/not-listed"));
        Assert.All(models.Where(model => (string?)model!["id"] == "cortecs/multi"), model => Assert.Null(model!["tags"]));
    }

    [Fact]
    public async Task Cortecs_images_keep_provider_options_cost_and_native_multipart_shape()
    {
        await using var host = await StartAsync(request => request.Path.StartsWith("/v1/models", StringComparison.Ordinal)
            ? FixtureHost.Json("""{"data":[{"id":"draw","tags":["Image-Gen","Image-Edit"]}]}""") : FixtureHost.Json(ImageResult));
        using var generation = await host.PostAsync("/api/images", """
            {"model":"cortecs/draw","prompt":"draw","providerOptions":{"cortecs":{"model":"forged","allowed_providers":["fixture"]}}}
            """, Cortecs);
        var generated = JsonNode.Parse(await GatewayTests.Success(generation))!;
        Assert.Equal("data:image/png;base64,AQID", (string?)generated["images"]![0]);
        Assert.Equal(0.009m, (decimal?)generated["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(450, (int?)generated["providerMetadata"]!["cortecs"]!["usage"]!["cost_details"]!["routing_fee_cost"]);
        Assert.Null(generated["providerMetadata"]!["cortecs"]!["data"]![0]!["b64_json"]);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/generations");
        Assert.Equal("draw", (string?)sent.Body!["model"]);
        Assert.Equal("fixture", (string?)sent.Body["allowed_providers"]![0]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("cortecs/draw"), "model");
        form.Add(new StringContent("edit"), "prompt");
        var image = new ByteArrayContent([1, 2, 3]);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(image, "image", "fixture.png");
        using var edit = await host.PostFormAsync("/v1/images/edits", form, Cortecs);
        Assert.Contains("AQID", await GatewayTests.Success(edit));
        var edited = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits");
        Assert.Contains("name=image;", edited.RawBody!);
        Assert.DoesNotContain("image[]", edited.RawBody!);

        using var chat = await host.PostAsync("/api/chat", """
            {"model":"cortecs/draw","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"draw"}]}]}
            """, Cortecs);
        Assert.Contains("AQID", await GatewayTests.Success(chat));
    }

    [Fact]
    public async Task Cortecs_rerank_preserves_native_documents_order_and_cost()
    {
        await using var host = await StartAsync(_ => FixtureHost.Json("""
            {"id":"rank-1","results":[{"index":1,"relevance_score":2.5,"document":{"text":"returned"}},{"index":0,"relevance_score":-2}],
             "usage":{"prompt_tokens":12,"completion_tokens":0,"total_tokens":12,"cost":2000}}
            """));
        using var response = await host.PostAsync("/api/rerank", """
            {"model":"cortecs/rank","query":"receipt","documents":{"type":"text","values":["first",{"image_url":"https://example.test/receipt.png"}]},
             "topN":2,"providerOptions":{"cortecs":{"return_documents":true,"query":"forged"}}}
            """, Cortecs);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(2.5, (double?)result["ranking"]![0]!["relevanceScore"]);
        Assert.Equal(1, (int?)result["ranking"]![0]!["index"]);
        Assert.Equal(0.002m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("returned", (string?)result["response"]!["body"]!["results"]![0]!["document"]!["text"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/rerank", upstream.Path);
        Assert.Equal("receipt", (string?)upstream.Body!["query"]);
        Assert.Equal("https://example.test/receipt.png", (string?)upstream.Body["documents"]![1]!["image_url"]);
        Assert.True((bool?)upstream.Body["return_documents"]);
    }

    [Fact]
    public async Task Cortecs_uses_native_OpenAI_decisions_and_System_One_assets()
    {
        await using var host = await StartAsync(request => request.Path == "/v1/decisions" ? FixtureHost.Json("""
            {"model":"clef","answers":[{"type":"predicate","name":"ok","probability":0.9}],"usage":{"input_tokens":12,"output_tokens":0,"cost":1000}}
            """) : FixtureHost.Json("""
            {"model":"clef","answers":{"ok":{"type":"noul","noul":0.9}},"usage":{"input_tokens":12,"output_tokens":0,"cost":1000}}
            """));
        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"cortecs/clef","input":"state","questions":[{"type":"predicate","name":"ok","instructions":"Is it ready?"}],"preference":"cost"}
            """, Cortecs);
        var decision = JsonNode.Parse(await GatewayTests.Success(native))!;
        Assert.Equal(12, (int?)decision["usage"]!["total_tokens"]);
        Assert.Equal(0.001m, (decimal?)decision["providerMetadata"]!["gateway"]!["cost"]);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/decisions").Body!;
        Assert.IsType<JsonArray>(sent["questions"]);
        Assert.Equal("cost", (string?)sent["preference"]);
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"cortecs/clef","state":[{"type":"text","text":"Inspect image:receipt.png"}],
             "questions":{"ok":{"type":"boolean","instructions":"Is it ready?"}},
             "providerOptions":{"cortecs":{"assets":{"receipt.png":{"type":"image","format":"png","data_base64":"AQID"}}}}}
            """, Cortecs);
        var sdkResult = JsonNode.Parse(await GatewayTests.Success(sdk))!;
        Assert.Equal(0.9, (double?)sdkResult["answers"]!["ok"]!["probability"]);
        Assert.Equal(0.001m, (decimal?)sdkResult["providerMetadata"]!["gateway"]!["cost"]);
        var systemOne = Assert.Single(host.Requests, r => r.Path == "/v1/systemone").Body!;
        Assert.Equal("AQID", (string?)systemOne["assets"]!["receipt.png"]!["data_base64"]);
        Assert.Equal("noul", (string?)systemOne["questions"]!["ok"]!["type"]);
    }

    [Theory]
    [InlineData("/api/decisions", false)]
    [InlineData("/v1/decisions", false)]
    [InlineData("/v1/decisions", true)]
    public async Task TensorX_translates_to_keyed_questions_and_preserves_actual_usage(string route, bool reportTotal)
    {
        var reply = JsonNode.Parse("""
            {"model":"vendor/decider","answers":{"urgent":{"type":"noul","noul":0.98}},"usage":{"input_tokens":256,"output_tokens":0},"native":{"detail":true}}
            """)!;
        if (reportTotal) reply["usage"]!["total_tokens"] = 257;
        await using var host = await StartAsync(_ => FixtureHost.Json(reply.ToJsonString()));
        using var response = await host.PostAsync(route, route == "/api/decisions" ? """
            {"model":"tensorx/vendor/decider","state":[{"type":"json","value":{"status":"down"}}],
             "questions":{"urgent":{"type":"boolean","instructions":"Is this urgent?"}},
             "providerOptions":{"tensorx":{"read_kwargs":{"decision_attention_layout":"state_sees_no_questions"}}}}
            """ : """
            {"model":"tensorx/vendor/decider","input":"state","questions":[{"type":"predicate","name":"urgent","instructions":"Is this urgent?"}],
             "read_kwargs":{"decision_attention_layout":"state_sees_no_questions"}}
            """, TensorX, ("x-request-id", "decision-fixture"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(256, (int?)result["usage"]![route == "/api/decisions" ? "inputTokens" : "input_tokens"]);
        if (route == "/v1/decisions") Assert.Equal(reportTotal ? 257 : 256, (int?)result["usage"]!["total_tokens"]);
        Assert.True((bool?)result["providerMetadata"]!["tensorx"]!["native"]!["detail"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/decisions", sent.Path);
        Assert.Equal("decision-fixture", sent.Headers["x-request-id"]);
        Assert.Equal("noul", (string?)sent.Body!["questions"]!["urgent"]!["type"]);
        Assert.Equal("state_sees_no_questions", (string?)sent.Body["read_kwargs"]!["decision_attention_layout"]);
        Assert.Null(sent.Body["input"]);
        Assert.Null(sent.Body["stream"]);
    }

    private static Task<FixtureHost> StartAsync(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, andyApiArWriterCortecs: true, configure: services => services.AddTensorX(), additionalHttpClients: ["tensorx"]);
}
