using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.SovereignEG;

namespace Streaik.Gateway.Tests;

public sealed class SovereignEGTests
{
    private static readonly (string, string) Key = ("X-sovereigneg-Key", "sovereigneg-fixture");
    private const string ImageData = "data:image/png;base64,AQID";
    private const string Catalog = """
        {"data":[{"id":"vendor/image-chat","modality":"chat","type":"image","display_name":"Chat","context_window":16384},
                 {"id":"all-minilm-l6-v2","modality":"embedding"},{"id":"vendor/Canvas","modality":"image"},
                 {"id":"vendor/Ranker","modality":"rerank"},{"id":"jev-1.13","modality":"decision"},
                 {"id":"legacy-embed","type":"embedding"},{"id":"future-model","modality":"future"},
                 {"id":"inactive","modality":"image","active":false}]}
        """;

    [Fact]
    public async Task Discovery_uses_modality_instead_of_type_or_model_name()
    {
        await using var host = await Start(_ => FixtureHost.Json(Catalog));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);

        Assert.Equal("language", (string?)models["sovereigneg/vendor/image-chat"]!["type"]);
        Assert.Equal("Chat", (string?)models["sovereigneg/vendor/image-chat"]!["name"]);
        Assert.Equal(16384, (int?)models["sovereigneg/vendor/image-chat"]!["context_window"]);
        Assert.Equal("embedding", (string?)models["sovereigneg/all-minilm-l6-v2"]!["type"]);
        Assert.Equal("image", (string?)models["sovereigneg/vendor/Canvas"]!["type"]);
        Assert.Equal("reranking", (string?)models["sovereigneg/vendor/Ranker"]!["type"]);
        Assert.Equal("decision", (string?)models["sovereigneg/jev-1.13"]!["type"]);
        Assert.Equal("embedding", (string?)models["sovereigneg/legacy-embed"]!["type"]);
        Assert.Equal("other", (string?)models["sovereigneg/future-model"]!["type"]);
        Assert.False(models.ContainsKey("sovereigneg/inactive"));
        AssertRequest(Assert.Single(host.Requests), "/v1/models");
    }

    [Fact]
    public async Task Rerank_preserves_mixed_documents_native_options_and_reported_usage()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"id":"req_123","model":"vendor/Ranker","results":[
              {"index":1,"relevance_score":0.98,"document":{"text":"Cairo"}},{"index":0,"relevance_score":0.07}],
              "usage":{"total_tokens":42,"search_units":1,"cost":0.1}}
            """));
        using var response = await host.PostAsync("/api/rerank", $$$$"""
            {"model":"sovereigneg/vendor/Ranker","query":"Capital of Egypt?","topN":2,
             "documents":{"type":"object","values":["Paris",{"text":"Cairo","image":"{{{{ImageData}}}}"}]},
             "providerOptions":{"sovereigneg":{"return_documents":true,"max_tokens_per_doc":500,"truncation":false,
              "user":"reader","model":"override","top_n":1,"unused":true}}}
            """, Key);
        var result = await Json(response);
        Assert.Equal(new[] { 1, 0 }, result["ranking"]!.AsArray().Select(row => (int)row!["index"]!));
        Assert.Equal(0.98, (double?)result["ranking"]![0]!["relevanceScore"]);
        Assert.Equal("req_123", (string?)result["response"]!["id"]);
        var metadata = result["providerMetadata"]!["sovereigneg"]!;
        Assert.Equal("Cairo", (string?)metadata["results"]![0]!["document"]!["text"]);
        Assert.Equal(0.1m, (decimal?)metadata["usage"]!["cost"]);
        Assert.Equal(42, (int?)metadata["usage"]!["total_tokens"]);
        Assert.Equal(1, (int?)metadata["usage"]!["search_units"]);
        Assert.Null(result["providerMetadata"]!["gateway"]);

        var sent = Assert.Single(host.Requests);
        AssertRequest(sent, "/v1/rerank");
        Assert.Equal("vendor/Ranker", (string?)sent.Body!["model"]);
        Assert.Equal("Capital of Egypt?", (string?)sent.Body["query"]);
        Assert.Equal(2, (int?)sent.Body["top_n"]);
        Assert.Equal("Paris", (string?)sent.Body["documents"]![0]);
        Assert.Equal("Cairo", (string?)sent.Body["documents"]![1]!["text"]);
        Assert.Equal(ImageData, (string?)sent.Body["documents"]![1]!["image"]);
        Assert.True((bool?)sent.Body["return_documents"]);
        Assert.False((bool?)sent.Body["truncation"]);
        Assert.Equal(500, (int?)sent.Body["max_tokens_per_doc"]);
        Assert.Equal("reader", (string?)sent.Body["user"]);
        Assert.Null(sent.Body["unused"]);
    }

    [Fact]
    public async Task OpenAI_decisions_keep_typed_answers_and_null_confidence_and_probabilities()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"decision","model":"jev-1.13","answers":[
             {"type":"predicate","name":"flag","probability":0.96},
             {"type":"choice","name":"route","choice":true,"confidence":null,"probabilities":null,"native_extension":true},
             {"type":"score","name":"priority","score":0.8,"confidence":0.7,"probabilities":[
              {"label":"later","value":0,"probability":0.2},{"label":"now","value":1,"probability":0.8}]},
             {"type":"refusal","name":"skip"}],"usage":{"input_tokens":312,"output_tokens":30,"total_tokens":342}}
            """));
        using var response = await host.PostAsync("/v1/decisions", $$$$"""
            {"model":"sovereigneg/jev-1.13","safety_identifier":"reader","input":[{"role":"user","content":[
             {"type":"input_text","text":"Delivery photo"},{"type":"input_image","image_url":"{{{{ImageData}}}}"}]}],
             "questions":[{"type":"predicate","name":"flag","instructions":"Is the package missing?"},
             {"type":"choice","name":"route","instructions":"Which route?","choices":[{"value":true},{"value":"billing"}]},
             {"type":"score","name":"priority","instructions":"How urgent?","levels":[{"label":"later"},{"label":"now"}]},
             {"type":"predicate","name":"skip","instructions":"One more question"}]}
            """, Key);
        var result = await Json(response);
        var answers = result["answers"]!.AsArray();
        Assert.Equal(new[] { "flag", "route", "priority", "skip" }, answers.Select(answer => (string)answer!["name"]!));
        Assert.Equal(0.96, (double?)answers[0]!["probability"]);
        Assert.True((bool?)answers[1]!["choice"]);
        Assert.True(answers[1]!.AsObject().TryGetPropertyValue("confidence", out var confidence) && confidence is null);
        Assert.True(answers[1]!.AsObject().TryGetPropertyValue("probabilities", out var probabilities) && probabilities is null);
        Assert.True((bool?)answers[1]!["native_extension"]);
        Assert.Equal(0.8, (double?)answers[2]!["score"]);
        Assert.Equal("now", (string?)answers[2]!["probabilities"]![1]!["label"]);
        Assert.Equal("refusal", (string?)answers[3]!["type"]);
        Assert.Equal(342, (int?)result["usage"]!["total_tokens"]);

        var sent = Assert.Single(host.Requests);
        AssertRequest(sent, "/v1/decisions");
        Assert.Equal("jev-1.13", (string?)sent.Body!["model"]);
        Assert.Equal("reader", (string?)sent.Body["safety_identifier"]);
        Assert.Equal(ImageData, (string?)sent.Body["input"]![0]!["content"]![1]!["image_url"]);
        Assert.True((bool?)sent.Body["questions"]![1]!["choices"]![0]!["value"]);
        Assert.Null(sent.Body["state"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SDK_decisions_use_System_One_with_structured_evidence_and_native_metadata(bool sdkState)
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json("""
                {"model":"jev-1.13","answers":{"route":{"type":"choice","choice":"billing","confidence":null,"probabilities":null},
                  "flag":{"type":"noul","noul":0.96},"priority":{"type":"score","score":0.79,"confidence":0.7,
                   "legend":{"0":"Later","1":{"when":"now"}},"probabilities":{"0":0.2,"1":0.8}}},
                 "usage":{"input_tokens":312,"output_tokens":30}}
                """);
            response.Headers.Add("x-request-id", "one-request");
            return response;
        });
        var state = sdkState
            ? """
              "state":[{"type":"text","text":"Delivery photo"},{"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}]
              """
            : """
              "state":[{"type":"json","value":{"incident":{"duplicate":true}}}]
              """;
        using var response = await host.PostAsync("/api/decisions", $$$$"""
            {"model":"sovereigneg/jev-1.13",{{{{state}}}},"questions":{
             "flag":{"type":"boolean","instructions":{"question":"Flag it?"},"criteria":{"true":{"flagged":true},"false":"Ignore"}},
             "route":{"type":"choice","instructions":"Where?","criteria":{"billing":null,"shipping":"Delivery"}},
             "priority":{"type":"score","instructions":"How urgent?","criteria":["Later",{"when":"now"}]}}}
            """, Key);
        var result = await Json(response);
        Assert.Equal(0.96, (double?)result["answers"]!["flag"]!["probability"]);
        Assert.Equal("billing", (string?)result["answers"]!["route"]!["choice"]);
        Assert.Null(result["answers"]!["route"]!["probabilities"]);
        Assert.Equal(0.79, (double?)result["answers"]!["priority"]!["score"]);
        Assert.Equal(0.8, (double?)result["answers"]!["priority"]!["probabilities"]!["1"]);
        Assert.Equal(312, (int?)result["usage"]!["inputTokens"]);
        Assert.Equal("one-request", (string?)result["response"]!["id"]);
        var native = result["providerMetadata"]!["sovereigneg"]!["answers"]!;
        Assert.True(native["route"]!.AsObject().ContainsKey("confidence"));
        Assert.Null(native["route"]!["confidence"]);
        Assert.Equal("now", (string?)native["priority"]!["legend"]!["1"]!["when"]);

        var sent = Assert.Single(host.Requests);
        AssertRequest(sent, "/v1/systemone");
        Assert.Equal("jev-1.13", (string?)sent.Body!["model"]);
        var questions = sent.Body["questions"]!;
        Assert.Equal("noul", (string?)questions["flag"]!["type"]);
        Assert.Equal("Flag it?", (string?)questions["flag"]!["instructions"]!["question"]);
        Assert.True((bool?)questions["flag"]!["criteria"]!["true"]!["flagged"]);
        Assert.True(questions["route"]!["criteria"]!.AsObject().ContainsKey("billing"));
        if (sdkState)
        {
            Assert.Equal("Delivery photo", (string?)sent.Body["state"]![0]);
            Assert.Equal("image_url", (string?)sent.Body["state"]![1]!["type"]);
            Assert.Equal(ImageData, (string?)sent.Body["state"]![1]!["image_url"]!["url"]);
        }
        else Assert.True((bool?)sent.Body["state"]!["incident"]!["duplicate"]);
        Assert.Null(sent.Body["stateFormat"]);
    }

    [Fact]
    public async Task Image_generation_uses_native_options_and_routes_API_chat_via_the_catalog()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/models" => FixtureHost.Json(Catalog),
            "/v1/images/generations" => FixtureHost.Json("""
                {"created":1700000000,"data":[{"b64_json":"AQID"}],"output_format":"png","native_extension":{"seed":42}}
                """),
            _ => throw new InvalidOperationException("Unexpected path: " + sent.Path)
        });
        using var native = await host.PostAsync("/v1/images/generations", """
            {"model":"sovereigneg/vendor/Canvas","prompt":"A tree","size":"1024x1024","sovereigneg":{"seed":42}}
            """, Key);
        Assert.Equal("AQID", (string?)(await Json(native))["data"]![0]!["b64_json"]);
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"sovereigneg/vendor/Canvas","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"A tree"}]}]}
            """, Key);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("generate_image", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("native_extension", wire);

        Assert.Collection(host.Requests, direct =>
        {
            AssertImageRequest(direct);
            Assert.Equal(42, (int?)direct.Body!["seed"]);
            Assert.Equal("1024x1024", (string?)direct.Body["size"]);
        }, catalog => AssertRequest(catalog, "/v1/models"), AssertImageRequest);
    }

    [Fact]
    public async Task Hosted_images_are_inlined_without_credentials_unless_URL_output_is_explicit()
    {
        const string url = "https://cdn.sovereigneg.com/generated.png";
        await using var host = await Start(sent =>
        {
            if (sent.Path == "/v1/images/generations") return FixtureHost.Json($$"""{"created":1,"data":[{"url":"{{url}}"}]}""");
            Assert.Equal(("cdn.sovereigneg.com", "/generated.png"), (sent.Host, sent.Path));
            Assert.False(sent.Headers.ContainsKey("Authorization"));
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var inline = await host.PostAsync("/v1/images/generations", """
            {"model":"sovereigneg/vendor/Canvas","prompt":"A tree"}
            """, Key);
        var image = (await Json(inline))["data"]![0]!;
        Assert.Equal("AQID", (string?)image["b64_json"]);
        Assert.Null(image["url"]);
        using var hosted = await host.PostAsync("/v1/images/generations", """
            {"model":"sovereigneg/vendor/Canvas","prompt":"A tree","response_format":"url"}
            """, Key);
        Assert.Equal(url, (string?)(await Json(hosted))["data"]![0]!["url"]);
        Assert.Collection(host.Requests, AssertImageRequest, sent => Assert.Equal("/generated.png", sent.Path), sent =>
        {
            AssertRequest(sent, "/v1/images/generations");
            Assert.Equal("url", (string?)sent.Body!["response_format"]);
        });
    }

    [Fact]
    public async Task Image_edits_and_native_streaming_are_not_sent_upstream()
    {
        await using var host = await Start(sent => throw new InvalidOperationException("Unexpected path: " + sent.Path));
        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"sovereigneg/vendor/Canvas","prompt":"Edit","images":[{"image_url":"{{ImageData}}"}]}
            """, Key);
        using var stream = await host.PostAsync("/v1/images/generations", """
            {"model":"sovereigneg/vendor/Canvas","prompt":"Generate","stream":true}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stream.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static void AssertImageRequest(FixtureHost.UpstreamRequest sent)
    {
        AssertRequest(sent, "/v1/images/generations");
        Assert.Equal("vendor/Canvas", (string?)sent.Body!["model"]);
        Assert.Equal("A tree", (string?)sent.Body["prompt"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.Null(sent.Body["stream"]);
    }

    private static void AssertRequest(FixtureHost.UpstreamRequest sent, string path)
    {
        Assert.Equal(("backend.sovereigneg.com", path), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Key.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(Key.Item1));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddSovereignEG(), additionalHttpClients: ["sovereigneg", "sovereigneg-assets"]);

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => JsonNode.Parse(await GatewayTests.Success(response))!.AsObject();
}
