using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SufyTrustedRouterVivgridTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string VivgridCatalog = """
        {"data":[{"id":"vendor/Model","owned_by":"vendor"},{"id":"vendor/paint","type":"image"},
        {"id":"vendor/reader","type":"tts"},{"id":"vendor/listener","type":"stt"},{"id":"vendor/rerank"}]}
        """;
    private static readonly (string, string) Sufy = Key("sufy"), Trusted = Key("trustedrouter"), Vivgrid = Key("vivgrid");

    [Fact]
    public async Task Discovery_uses_the_right_hosts_and_does_not_share_credential_scoped_catalogs()
    {
        await using var host = await Start(request => request.Host switch
        {
            "openai.sufy.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"root"}]}"""),
            "api.trustedrouter.com" => FixtureHost.Json("""{"data":[{"id":"trustedrouter/new","name":"Native preset"}]}"""),
            "api.vivgrid.com" when request.Headers["Authorization"] == "Bearer other" => FixtureHost.Json("""{"data":[{"id":"other/Model"}]}"""),
            "api.vivgrid.com" => FixtureHost.Json(VivgridCatalog),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        var catalog = await List(Sufy, Trusted, Vivgrid);
        Assert.Equal("root", (string?)catalog["sufy/vendor/Model"]["owned_by"]);
        Assert.Equal("language", (string?)catalog["sufy/vendor/Model"]["type"]);
        Assert.Equal("Native preset", (string?)catalog["trustedrouter/trustedrouter/new"]["name"]);
        Assert.DoesNotContain("trustedrouter/trustedrouter/auto", catalog.Keys);
        Assert.Equal("image", (string?)catalog["vivgrid/vendor/paint"]["type"]);
        Assert.Equal("speech", (string?)catalog["vivgrid/vendor/reader"]["type"]);
        Assert.Equal("transcription", (string?)catalog["vivgrid/vendor/listener"]["type"]);
        Assert.Equal("reranking", (string?)catalog["vivgrid/vendor/rerank"]["type"]);
        Assert.DoesNotContain("vivgrid/vendor/Model", (await List((Vivgrid.Item1, "other"))).Keys);
        Assert.Contains("vivgrid/vendor/Model", (await List(Vivgrid)).Keys);

        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
        Assert.DoesNotContain(Assert.Single(host.Requests, request => request.Host == "openai.sufy.com").Headers.Keys,
            name => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-Sufy", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Bearer " + Trusted.Item2, host.Requests.Single(request => request.Host == "api.trustedrouter.com").Headers["Authorization"]);

        async Task<Dictionary<string, JsonNode>> List(params (string, string)[] keys)
        {
            using var response = await host.GetAsync("/v1/models", keys);
            return (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!, model => model!);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task TrustedRouter_only_falls_back_when_discovery_is_unsupported(HttpStatusCode status, bool fallback)
    {
        await using var host = await Start(_ => FixtureHost.Json("{}", status));
        using var response = await host.GetAsync("/v1/models", Trusted);
        var models = (await Json(response))["data"]!.AsArray();
        Assert.Equal(fallback, models.Any(model => (string?)model!["id"] == "trustedrouter/trustedrouter/auto"));
    }

    [Theory]
    [InlineData("sufy", Chat, false, Chat)]
    [InlineData("sufy", Chat, true, Chat)]
    [InlineData("sufy", Responses, true, Chat)]
    [InlineData("sufy", Messages, false, Chat)]
    [InlineData("sufy", Vercel, true, Chat)]
    [InlineData("trustedrouter", Chat, false, Chat)]
    [InlineData("trustedrouter", Responses, false, Responses)]
    [InlineData("trustedrouter", Responses, true, Responses)]
    [InlineData("trustedrouter", Messages, false, Responses)]
    [InlineData("trustedrouter", Messages, true, Responses)]
    [InlineData("trustedrouter", Vercel, true, Responses)]
    [InlineData("vivgrid", Chat, true, Chat)]
    [InlineData("vivgrid", Responses, false, Responses)]
    [InlineData("vivgrid", Responses, true, Responses)]
    [InlineData("vivgrid", Messages, true, Chat)]
    [InlineData("vivgrid", Vercel, true, Chat)]
    public async Task Routes_keep_native_extensions_and_dialect(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(request => request.Path != "/v1/models" ? FixtureHost.Reply(request with { Path = upstream }) : FixtureHost.Json(VivgridCatalog));
        var model = provider == "trustedrouter" ? "trustedrouter/auto" : "vendor/Model";
        var body = GatewayTests.Request(route, $"{provider}/{model}", stream);
        var options = JsonNode.Parse("""{"custom":{"array":[1,null,false]},"model":"forged","stream":false,"authorization":"forged"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else if (route == Messages) body["providerOptions"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Sufy, Trusted, Vivgrid);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal($"api.{provider}.com", sent.Host);
        Assert.Equal(provider == "sufy" ? "/aitoken" + upstream : upstream, sent.Path);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.Null(sent.Body!["authorization"]);
        Assert.Null(sent.Body[provider]);
        Assert.Equal(model, (string?)sent.Body["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(options!["custom"], sent.Body["custom"]));
        if (provider == "trustedrouter" && route == Vercel) Assert.Null(sent.Body["include"]);
        Assert.All(new[] { Sufy, Trusted, Vivgrid }, key => Assert.False(sent.Headers.ContainsKey(key.Item1)));
    }

    [Fact]
    public async Task TrustedRouter_replays_native_assistant_items_from_Vercel_metadata()
    {
        await using var host = await Start(FixtureHost.Reply);
        const string model = "trustedrouter/trustedrouter/auto";
        var body = GatewayTests.Request(Vercel, model, true);
        using var first = await host.PostAsync(Vercel, body.ToJsonString(), Trusted);
        var metadata = GatewayTests.Part(await GatewayTests.Success(first), "text-end")["providerMetadata"]!;
        var message = JsonNode.Parse("""{"id":"answer","role":"assistant","parts":[{"type":"text","text":"hello"}]}""")!;
        message["parts"]![0]!["providerMetadata"] = metadata.DeepClone();
        body["messages"]!.AsArray().Add(message);
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var second = await host.PostAsync(Vercel, body.ToJsonString(), Trusted);
        await GatewayTests.Success(second);
        var replay = host.Requests.Last().Body!["input"]!.AsArray().Single(item => (string?)item!["id"] == "msg_r");
        Assert.Equal(4, (int?)replay!["content"]![0]!["future_content"]);
    }

    [Theory]
    [InlineData("sufy", "reasoning_content")]
    [InlineData("vivgrid", "reasoning")]
    public async Task Compatible_chats_replay_the_same_native_reasoning_field(string provider, string field)
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Json(VivgridCatalog) : FixtureHost.Sse($$"""
            {"id":"turn","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"{{field}}":"thinking","content":"answer"},"finish_reason":"stop"}]}
            """, "[DONE]"));
        var body = GatewayTests.Request(Vercel, $"{provider}/vendor/Model", true);
        using var first = await host.PostAsync(Vercel, body.ToJsonString(), Key(provider));
        var metadata = GatewayTests.Part(await GatewayTests.Success(first), "reasoning-end")["providerMetadata"];
        var assistant = JsonNode.Parse("""
            {"id":"a","role":"assistant","parts":[{"type":"reasoning","text":"thinking"},{"type":"text","text":"answer"}]}
            """)!;
        assistant["parts"]![0]!["providerMetadata"] = metadata!.DeepClone();
        body["messages"]!.AsArray().Add(assistant);
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var second = await host.PostAsync(Vercel, body.ToJsonString(), Key(provider));
        await GatewayTests.Success(second);
        Assert.Equal("thinking", (string?)host.Requests.Last().Body!["messages"]![1]![field]);
    }

    [Fact]
    public async Task Vivgrid_media_keeps_native_fields_and_fetches_inline_assets_without_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(VivgridCatalog),
            "/v1/images/generations" => FixtureHost.Json("""{"data":[{"url":"https://cdn.example.test/result.png","trace":{"id":4}}],"future":[null,true]}"""),
            "/result.png" => Bytes("image/png"),
            "/v1/audio/speech" => Bytes("audio/mpeg"),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"segments":[{"text":"hello","start_second":0.5,"end_second":1.25}],"language":"en","trace":{"id":7}}"""),
            "/v1/rerank" => FixtureHost.Json("""{"id":"rank","results":[{"index":1,"relevance_score":0.9,"future":true}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var images = await host.PostAsync("/api/images", """
            {"model":"vivgrid/vendor/paint","prompt":"draw","providerOptions":{"vivgrid":{"future":[null,true],"model":"forged"}}}
            """, Vivgrid);
        var image = await Json(images);
        Assert.Equal("data:image/png;base64,AQID", (string?)image["images"]![0]);
        Assert.Contains("trace", image["providerMetadata"]!.ToJsonString());
        Assert.DoesNotContain("cdn.example.test", image.ToJsonString());
        var delivery = Assert.Single(host.Requests, request => request.Host == "cdn.example.test");
        Assert.False(delivery.Headers.ContainsKey("Authorization"));
        Assert.False(delivery.Headers.ContainsKey(Vivgrid.Item1));

        using var chatImage = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "vivgrid/vendor/paint", true).ToJsonString(), Vivgrid);
        Assert.Contains("image/png", await GatewayTests.Success(chatImage));

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"vivgrid/vendor/reader","text":"read","voice":"v","providerOptions":{"vivgrid":{"future":[null,2]}}}
            """, Vivgrid);
        Assert.Equal("AQID", (string?)(await Json(speech))["audio"]!["base64"]);

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"vivgrid/vendor/listener","audio":"AQID","mediaType":"audio/wav","providerOptions":{"vivgrid":{"future":{"id":7},"model":"forged"}}}
            """, Vivgrid);
        var transcription = await Json(transcript);
        Assert.Equal("hello", (string?)transcription["text"]);
        Assert.Equal(0.5, (double?)transcription["segments"]![0]!["startSecond"]);
        Assert.Contains("trace", transcription["providerMetadata"]!.ToJsonString());

        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"vivgrid/vendor/rerank","query":"find","topN":1,"documents":{"type":"text","values":["one",{"text":"two"}]},
            "providerOptions":{"vivgrid":{"future":{"id":9}}}}
            """, Vivgrid);
        var ranked = await Json(rerank);
        Assert.Equal(1, (int?)ranked["ranking"]![0]!["index"]);
        Assert.Contains("future", ranked["providerMetadata"]!.ToJsonString());

        var posts = host.Requests.Where(request => request.Host == "api.vivgrid.com" && request.Method == "POST").ToArray();
        Assert.All(posts, request => Assert.Equal("Bearer " + Vivgrid.Item2, request.Headers["Authorization"]));
        Assert.Equal("vendor/paint", (string?)posts[0].Body!["model"]);
        Assert.True((bool?)posts[0].Body!["future"]![1]);
        Assert.Equal(2, (int?)posts[2].Body!["future"]![1]);
        Assert.Contains("\"id\":7", posts[3].RawBody);
        Assert.DoesNotContain("forged", posts[3].RawBody);
        Assert.Equal("two", (string?)posts[4].Body!["documents"]![1]);
        Assert.Equal(9, (int?)posts[4].Body!["future"]!["id"]);
    }

    [Fact]
    public async Task Vivgrid_file_transcription_passes_through_native_output_and_frames_batch_results_for_Vercel()
    {
        await using var host = await Start(request => request.RawBody!.Contains("\r\n\r\nplain\r\n", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new StringContent("an unstructured transcript") }
            : FixtureHost.Json("""{"text":"hello","trace":{"id":7}}"""));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("vivgrid/vendor/listener"), "model");
        form.Add(new StringContent("text"), "response_format");
        form.Add(new StringContent("""{"future":"plain"}"""), "vivgrid");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Vivgrid);
        Assert.Equal("an unstructured transcript", await GatewayTests.Success(native));

        using var stream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"vivgrid/vendor/listener","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true}
            """, Vivgrid);
        var wire = await GatewayTests.Success(stream);
        Assert.True(wire.Contains("hello", StringComparison.Ordinal), wire);
        Assert.Contains("trace", wire);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("vendor/listener", request.RawBody);
            Assert.DoesNotContain("vivgrid/vendor/listener", request.RawBody);
            Assert.False(request.Stream);
        });
    }

    private static HttpResponseMessage Bytes(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddSUFY().AddTrustedRouter().AddVivgrid(),
            additionalHttpClients: ["sufy", "sufy-catalog", "trustedrouter", "vivgrid", "vivgrid-assets"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
}
