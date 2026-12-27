using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class TheRouterAIVeniceVultrTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Router = "api.therouter.ai", Venice = "api.venice.ai", Vultr = "api.vultrinference.com";
    private const string Native = """{"nested":[null,false,9007199254740993,{"empty":[]}]}""";

    [Fact]
    public async Task Discovery_uses_the_right_credentials_and_preserves_catalog_variants()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Router, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","display_name":"Router Chat","context_length":8192}]}"""),
            (Venice, "/api/v1/models?type=all") => FixtureHost.Json("""
                {"data":[{"id":"vendor/Chat","type":"text","model_spec":{"name":"Venice Chat","availableContextTokens":16384}},
                         {"id":"vendor/old","model_spec":{"deprecated":true}},{"id":"classifier","type":"decision","model_spec":{"maxStateTokens":4096}},
                         {"id":"parakeet","type":"asr"},{"id":"nano-edit","type":"inpaint"},{"id":"kokoro","type":"tts"}]}
                """),
            (Venice, "/api/v1/characters?limit=100&offset=0") => FixtureHost.Json("""{"data":[{"slug":"reader","modelId":"vendor/Chat","name":"Reader"}]}"""),
            (Vultr, "/v1/models/all") => FixtureHost.Json("""{"chat":[{"id":"vendor/Chat"}],"speech":[{"id":"tts"}],"transcription":[{"id":"whisper"}],"image":[{"id":"multi"}],"video":[{"id":"multi"}]}"""),
            (Vultr, "/v1/audio/voices") => FixtureHost.Json("""{"tts":["alto"]}"""),
            (Vultr, "/v1/vector_store") => FixtureHost.Json("""{"collections":[{"id":"store-1","name":"Notes"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var noKey = Assert.Single(host.Requests);
        Assert.Equal(Venice, noKey.Host);
        Assert.False(noKey.Headers.ContainsKey("Authorization"));

        using var response = await host.GetAsync("/v1/models", Key("therouterai"), Key("venice"), Key("vultr"));
        var models = (await Body(response))["data"]!.AsArray();
        string? Type(string id) => (string?)models.Single(item => (string?)item!["id"] == id)!["type"];
        Assert.Equal("language", Type("therouterai/therouter/auto"));
        Assert.Equal("language", Type("venice/vendor/Chat:character_slug=reader"));
        Assert.Equal("decision", Type("venice/classifier"));
        Assert.Equal("transcription", Type("venice/parakeet"));
        Assert.Equal("image", Type("venice/nano-edit"));
        Assert.Equal("speech", Type("venice/kokoro"));
        Assert.Equal("speech", Type("vultr/tts/alto"));
        Assert.Equal("language", Type("vultr/vendor/Chat/store-1"));
        Assert.DoesNotContain(models, item => (string?)item!["id"] == "venice/vendor/old");
        foreach (var request in host.Requests.Skip(1))
            Assert.Equal("Bearer " + (request.Host == Router ? "therouterai" : request.Host == Venice ? "venice" : "vultr") + "-fixture", request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("therouterai", Router, Chat, Chat, false)]
    [InlineData("therouterai", Router, Responses, Responses, true)]
    [InlineData("therouterai", Router, Messages, Messages, false)]
    [InlineData("therouterai", Router, Vercel, Chat, true)]
    [InlineData("vultr", Vultr, Chat, Chat, true)]
    [InlineData("vultr", Vultr, Responses, Responses, false)]
    [InlineData("vultr", Vultr, Messages, Messages, true)]
    [InlineData("vultr", Vultr, Vercel, Responses, true)]
    [InlineData("venice", Venice, Chat, Chat, false)]
    [InlineData("venice", Venice, Responses, Chat, false)]
    [InlineData("venice", Venice, Messages, Chat, true)]
    [InlineData("venice", Venice, Vercel, Chat, true)]
    public async Task Text_uses_native_dialects_and_forwards_scoped_options(string id, string origin, string route, string native, bool stream)
    {
        await using var host = await Start(request => request.Path.Contains("/models", StringComparison.Ordinal)
            ? FixtureHost.Json(origin == Vultr ? """{"chat":[{"id":"vendor/Model"}]}""" : """{"data":[{"id":"vendor/Model"}]}""")
            : FixtureHost.Reply(request with { Path = native }));
        var request = GatewayTests.Request(route, $"{id}/vendor/Model", stream);
        request[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [id] = JsonNode.Parse($$$"""
            {"future_native":{{{Native}}},"model":"wrong","stream":{{{(!stream).ToString().ToLowerInvariant()}}},"authorization":"wrong"}
            """), ["unselected"] = new JsonObject { ["leak"] = true } };
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(id));
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        var sent = Assert.Single(host.Requests, request => request.Method == HttpMethod.Post.Method);
        Assert.Equal(origin, sent.Host);
        Assert.Equal((origin == Venice ? "/api" : "") + native, sent.Path);
        Assert.Equal($"Bearer {id}-fixture", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["future_native"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["providerMetadata"]);
        if (native == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Venice_character_and_citations_flow_over_existing_chat_adapters()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/chat/completions" => FixtureHost.Sse("""
                {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"base","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":null}],"venice_parameters":{"web_search_citations":[{"url":"https://example.test/article","title":"Article","native":{"n":9007199254740993}}]}}
                """, """
                {"id":"c-1","object":"chat.completion.chunk","created":1,"model":"base","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}
                """),
            _ => FixtureHost.Json("""{"data":[]}""")
        });
        var request = GatewayTests.Request(Vercel, "venice/base:character_slug=reader", stream: true);
        request["providerMetadata"] = JsonNode.Parse("""{"venice":{"venice_parameters":{"enable_web_search":"on","character_slug":"wrong"}}}""");
        using var response = await host.PostAsync(Vercel, request.ToJsonString(), Key("venice"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("source-url", wire);
        Assert.Contains("https://example.test/article", wire);
        Assert.Contains("9007199254740993", wire);
        var sent = host.Requests.Single(request => request.Path == "/api/v1/chat/completions");
        Assert.Equal("base", (string?)sent.Body!["model"]);
        Assert.Equal("reader", (string?)sent.Body["venice_parameters"]!["character_slug"]);
        Assert.Equal("on", (string?)sent.Body["venice_parameters"]!["enable_web_search"]);
    }

    [Fact]
    public async Task Venice_image_and_vultr_video_return_inline_media_without_an_upstream_stream_requirement()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Venice, "/api/v1/image/generate") => FixtureHost.Json("""{"images":["AQID"],"format":"png","future":{"value":9007199254740993}}"""),
            (Vultr, "/v1/videos") => FixtureHost.Json("""{"id":"clip_1","status":"queued"}"""),
            (Vultr, "/v1/videos/clip_1") => FixtureHost.Json("""{"id":"clip_1","status":"completed","future":[null,true]}"""),
            (Vultr, "/v1/videos/clip_1/content") => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3])
                { Headers = { ContentType = new MediaTypeHeaderValue("video/mp4") } } },
            _ => throw new InvalidOperationException(request.Path)
        }, references: true);
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"venice/paint","prompt":"draw","size":"1024x768","stream":true,"venice":{"model":"wrong","future":{"x":[null,false]}}}
            """, Key("venice"));
        var frames = await GatewayTests.Success(image);
        Assert.Contains("AQID", frames);
        Assert.Contains("9007199254740993", frames);
        var sent = host.Requests.Single();
        Assert.Null(sent.Body!["stream"]);
        Assert.Equal("paint", (string?)sent.Body["model"]);
        Assert.Equal(1024, (int?)sent.Body["width"]);

        using var start = await host.PostAsync("/api/videos", """{"model":"vultr/video","prompt":"motion","duration":5}""", Key("vultr"));
        var operation = (string)(await Body(start))["operation"]!;
        using var wrong = await host.GetAsync("/api/videos/" + operation, ("X-Vultr-Key", "different-key"));
        Assert.False(wrong.IsSuccessStatusCode);
        using var poll = await host.GetAsync("/api/videos/" + operation, Key("vultr"));
        var video = await Body(poll);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.True((bool?)video["providerMetadata"]!["vultr"]!["future"]![1]);
        Assert.All(host.Requests.Where(request => request.Host == Vultr), request => Assert.Equal("Bearer vultr-fixture", request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Batch_and_streamed_transcription_preserve_native_fields_and_timestamps()
    {
        await using var host = await Start(request => request.Host switch
        {
            Router => FixtureHost.Json("""{"text":"router transcript","future":{"value":9007199254740993}}"""),
            Venice => FixtureHost.Json("""{"text":"venice transcript","timestamps":{"segment":[{"text":"venice transcript","start":0.25,"end":0.75}]} }"""),
            Vultr => FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"vultr "}""",
                """{"type":"transcript.text.done","text":"vultr transcript","future":[null,false,9007199254740993]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var batch = await host.PostAsync("/api/transcriptions", $$$"""
            {"model":"therouterai/asr","audio":"AQID","mediaType":"audio/wav","providerOptions":{"therouterai":{"native":{{{Native}}},"model":"wrong"} } }
            """, Key("therouterai"));
        var result = await Body(batch);
        Assert.Equal("router transcript", (string?)result["text"]);
        Assert.Equal(9007199254740993L, (long?)result["providerMetadata"]!["therouterai"]!["future"]!["value"]);
        var multipart = host.Requests.Single().RawBody!;
        Assert.Contains("name=native", multipart);
        Assert.Contains(Native, multipart);
        Assert.DoesNotContain("wrong", multipart);

        using var form = new MultipartFormDataContent { { new StringContent("venice/asr"), "model" },
            { new StringContent("verbose_json"), "response_format" } };
        form.Add(Binary("audio/wav"), "file", "audio.wav");
        using var verbose = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("venice"));
        var segments = (await Body(verbose))["segments"]!.AsArray();
        Assert.Equal(0.25d, (double?)Assert.Single(segments)!["start"]);
        var veniceForm = host.Requests.Single(request => request.Host == Venice).RawBody!;
        Assert.Contains("name=timestamps", veniceForm);
        Assert.DoesNotContain("verbose_json", veniceForm);

        using var streaming = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"vultr/whisper","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Key("vultr"));
        var wire = await GatewayTests.Success(streaming);
        Assert.Contains("vultr transcript", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Contains("name=stream", host.Requests.Single(request => request.Host == Vultr).RawBody);
    }

    [Fact]
    public async Task Venice_video_retrieves_binary_and_releases_the_native_queue()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/video/queue" => FixtureHost.Json("""{"queue_id":"video_1","model":"motion","future":[null,false]}"""),
            "/api/v1/video/retrieve" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"status":"PROCESSING","progress":15}"""),
            "/api/v1/video/retrieve" => new(HttpStatusCode.OK) { Content = Binary("video/mp4") },
            "/api/v1/video/complete" => FixtureHost.Json("""{"released":true,"future":9}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, references: true);
        using var start = await host.PostAsync("/api/videos", $$$"""
            {"model":"venice/motion","prompt":"waves","duration":5,"providerOptions":{"venice":{"queue":{"native":{{{Native}}},"model":"wrong"} } } }
            """, Key("venice"));
        var operation = (string)(await Body(start))["operation"]!;
        var queue = host.Requests.Single();
        Assert.Equal("motion", (string?)queue.Body!["model"]);
        Assert.Equal("5s", (string?)queue.Body["duration"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), queue.Body["native"]));
        using var pending = await host.GetAsync("/api/videos/" + operation, Key("venice"));
        Assert.Equal(15, (int?)(await Body(pending))["providerMetadata"]!["venice"]!["progress"]);
        using var complete = await host.GetAsync("/api/videos/" + operation, Key("venice"));
        var body = await Body(complete);
        Assert.Equal("AQID", (string?)body["videos"]![0]!["data"]);
        Assert.Equal(9, (int?)body["providerMetadata"]!["venice"]!["cleanup"]!["response"]!["future"]);
        Assert.Equal("video_1", (string?)host.Requests.Last().Body!["queue_id"]);
    }

    [Fact]
    public async Task Decisions_and_reranking_keep_provider_response_metadata()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Venice, "/api/v1/decisions") => FixtureHost.Json($$$"""
                {"model":"classifier","answers":{"{{{request.Body!["questions"]!.AsObject().Single().Key}}}":{"type":"noul","noul":0.75,"native":{{{Native}}}}},"usage":{"input_tokens":3,"output_tokens":1}}
                """),
            (Vultr, "/v1/systemone") => FixtureHost.Json("""
                {"model":"classifier","answers":[{"type":"predicate","name":"item","probability":0.5,"native":[null,7]}],"usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}}
                """),
            (Vultr, "/v1/rerank") => FixtureHost.Json("""{"id":"rank-1","results":[{"index":0,"score":0.8}],"future":[null,19]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var venice = await host.PostAsync("/api/decisions", $$$"""
            {"model":"venice/classifier","state":[{"type":"text","text":"ready"}],"questions":{"item":{"type":"boolean","instructions":"Is it ready?"}},"providerOptions":{"venice":{"future":{{{Native}}} } } }
            """, Key("venice"));
        var decision = await Body(venice);
        Assert.Equal(0.75d, (double?)decision["answers"]!["item"]!["probability"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), decision["providerMetadata"]!["venice"]!["answers"]!["item"]!["native"]));

        using var vultr = await host.PostAsync("/v1/decisions", """
            {"model":"vultr/classifier","input":"ready","questions":[{"type":"predicate","name":"item","instructions":"Is it ready?"}]}
            """, Key("vultr"));
        Assert.Equal(7, (int?)(await Body(vultr))["providerMetadata"]!["vultr"]!["answers"]![0]!["native"]![1]);

        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"vultr/relevance","query":"hello","documents":{"type":"text","values":["greeting"]},"topN":1}
            """, Key("vultr"));
        var ranking = await Body(rank);
        Assert.Equal(0.8d, (double?)ranking["ranking"]![0]!["relevanceScore"]);
        Assert.Equal(19, (int?)ranking["providerMetadata"]!["vultr"]!["future"]![1]);
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"{id}-fixture");
    private static ByteArrayContent Binary(string type) => new([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, bool references = false)
        => FixtureHost.StartAsync(upstream, configure: services =>
        {
            services.AddTheRouterAI().AddVenice().AddVultr();
            if (references) services.AddStreaikReferences();
        }, configureHost: builder => builder.Configuration["Providers:venice:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["therouterai", "venice", "venice-assets", "vultr", "vultr-assets"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
