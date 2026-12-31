using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class CARouterDatabricksDeepInfraTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Db = "fixture-workspace.cloud.databricks.com", Di = "api.deepinfra.com", Ca = "carouter.ai";
    private const string Raw = "[false,null,12345678901234567890.12345]";
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture-key");

    [Fact]
    public async Task Discovery_is_credential_scoped_and_keeps_native_ids_and_modalities()
    {
        const string workspace = "/api/2.1/unity-catalog/model-services?parent=schemas/system.ai&page_size=100";
        await using var host = await Start(sent => (sent.Host, sent.Path) switch
        {
            (Ca, "/v1/models") => Authed(sent, "carouter", FixtureHost.Json("""{"data":[{"id":"vendor/Model","context_length":32000,"pricing":{"input_per_million":1,"output_per_million":4}}]}""")),
            (Db, workspace) => Authed(sent, "databricks", FixtureHost.Json("""{"model_services":[{"id":"system/ai/inference-one"}],"next_page_token":"p+1"}""")),
            (Db, workspace + "&page_token=p%2B1") => FixtureHost.Json("""{"model_services":[{"id":"system/ai/inference-embed"}]}"""),
            (Di, "/v1/models") => Authed(sent, "deepinfra", FixtureHost.Json("""{"data":[{"id":"vendor/custom","model_type":"text-to-video"},{"id":"vendor/chat"}]}""")),
            (Di, "/typesafe/v1/models") => FixtureHost.Json("""{"models":[{"name":"system-one","description":"Decision model","release_date":"2026-01-01"}]}"""),
            _ => throw new InvalidOperationException($"{sent.Host}{sent.Path}")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("databricks/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var configured = await host.GetAsync("/v1/models", Key("carouter"), Key("databricks"), Key("deepinfra"));
        var models = (await Body(configured))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(32000, (int?)models["carouter/vendor/Model"]!["context_window"]);
        Assert.Equal("language", (string?)models["databricks/inference-one"]!["type"]);
        Assert.Equal("embedding", (string?)models["databricks/inference-embed"]!["type"]);
        Assert.Equal("video", (string?)models["deepinfra/vendor/custom"]!["type"]);
        Assert.Equal("decision", (string?)models["deepinfra/system-one"]!["type"]);
    }

    [Theory]
    [InlineData("carouter", Ca, Chat, Chat, Chat, false)]
    [InlineData("carouter", Ca, Messages, Messages, Messages, false)]
    [InlineData("carouter", Ca, Messages, Messages, Messages, true)]
    [InlineData("carouter", Ca, Vercel, Responses, Responses, true)]
    [InlineData("databricks", Db, Chat, "/ai-gateway/mlflow/v1/chat/completions", Chat, true)]
    [InlineData("databricks", Db, Responses, "/ai-gateway/mlflow/v1/responses", Responses, false)]
    [InlineData("databricks", Db, Messages, "/ai-gateway/anthropic/v1/messages", Messages, true)]
    [InlineData("databricks", Db, Vercel, "/ai-gateway/mlflow/v1/chat/completions", Chat, true)]
    [InlineData("deepinfra", Di, Chat, Chat, Chat, false)]
    [InlineData("deepinfra", Di, Responses, Responses, Responses, true)]
    [InlineData("deepinfra", Di, Messages, "/anthropic/v1/messages", Messages, false)]
    [InlineData("deepinfra", Di, Vercel, Chat, Chat, true)]
    public async Task Text_routes_preserve_native_options_without_replacing_gateway_fields(string provider, string domain, string ingress,
        string upstream, string dialect, bool stream)
    {
        await using var host = await Start(sent =>
        {
            if (sent.Host == Di && sent.Path == "/v1/models") return FixtureHost.Json("""{"data":[]}""");
            Assert.Equal(domain, sent.Host);
            Assert.Equal(upstream, sent.Path);
            Assert.Equal("lab/Model", (string?)sent.Body!["model"]);
            Assert.Equal(Raw, sent.Body["vendor_field"]!.ToJsonString());
            Assert.Null(sent.Body["authorization"]);
            Assert.Null(sent.Body[provider]);
            Assert.Equal(stream, sent.Stream);
            if (dialect == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            if (provider == "carouter" && dialect == Responses && stream)
                return Authed(sent, provider, FixtureHost.Sse(
                    """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_r","content_index":0,"output_index":0,"delta":"hello"}""",
                    JsonNode.Parse($$$"""
                    {"type":"response.completed","sequence_number":2,"response":{"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"lab/Model",
                     "output":[{"id":"msg_r","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"hello","annotations":[]}]}],
                     "metadata":{"upstream_trace":"provider-trace"},"diagnostics":{{{Raw}}},"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3,"cost":0.04} } }
                    """)!.ToJsonString()));
            return Authed(sent, provider, FixtureHost.Reply(sent with { Path = dialect }));
        });
        var request = GatewayTests.Request(ingress, $"{provider}/lab/Model", stream);
        var options = JsonNode.Parse($$"""{"vendor_field":{{Raw}},"model":"wrong","authorization":"not-a-token"}""");
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options, ["unrelated"] = new JsonObject { ["leak"] = true } };
        else request[provider] = options;
        using var response = await host.PostAsync(ingress, request.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress == Vercel) Assert.Contains("[DONE]", wire);
        if (provider == "carouter" && dialect == Responses)
        {
            Assert.Contains("provider-trace", wire);
            Assert.Contains(Raw, wire);
            Assert.Contains("0.04", wire);
        }
        Assert.Single(host.Requests, sent => sent.Path == upstream);
    }

    [Theory]
    [InlineData("carouter", "/v1/embeddings")]
    [InlineData("databricks", "/ai-gateway/mlflow/v1/embeddings")]
    [InlineData("deepinfra", "/v1/embeddings")]
    public async Task Embeddings_preserve_raw_options_and_provider_response(string provider, string upstream)
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal(upstream, sent.Path);
            Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
            Assert.Equal(Raw, sent.Body["vendor_field"]!.ToJsonString());
            return Authed(sent, provider, FixtureHost.Json($$"""
                {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],"model":"vendor/embed","usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{{Raw}}}
                """));
        });
        using var response = await host.PostAsync("/api/embeddings", $$$"""
            {"model":"{{{provider}}}/vendor/embed","values":["hi"],"providerOptions":{"{{{provider}}}":{"vendor_field":{{{Raw}}} },"unrelated":{"leak":true} } }
            """, Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("diagnostics", wire);
        Assert.Contains(Raw, wire);
    }

    [Theory]
    [InlineData("carouter", "/v1/rerank", "query")]
    [InlineData("deepinfra", "/v1/inference/vendor/rerank", "queries")]
    public async Task Reranking_maps_results_and_keeps_raw_metadata(string provider, string upstream, string queryField)
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal(upstream, sent.Path);
            Assert.Equal(Raw, sent.Body!["vendor_field"]!.ToJsonString());
            Assert.NotNull(sent.Body[queryField]);
            Assert.Null(sent.Body["unrelated"]);
            return Authed(sent, provider, FixtureHost.Json(provider == "deepinfra"
                ? """{"scores":[0.1,0.9],"diagnostics":{"debug":true}}"""
                : """{"results":[{"index":0,"relevance_score":0.1},{"index":1,"relevance_score":0.9}],"diagnostics":{"debug":true},"usage":{"cost":0.02}}"""));
        });
        using var response = await host.PostAsync("/api/rerank", $$$"""
            {"model":"{{{provider}}}/vendor/rerank","query":"q","topN":1,"documents":{"type":"text","values":["a","b"]},
             "providerOptions":{"{{{provider}}}":{"vendor_field":{{{Raw}}},"queries":["ignored"]},"unrelated":{"leak":true} } }
            """, Key(provider));
        var body = await Body(response);
        Assert.Equal(1, (int?)Assert.Single(body["ranking"]!.AsArray())!["index"]);
        Assert.True((bool?)body["providerMetadata"]![provider]!["diagnostics"]!["debug"]);
        if (provider == "carouter")
        {
            Assert.Equal(0.02m, (decimal?)body["providerMetadata"]!["gateway"]!["cost"]);
            Assert.Null(body["providerMetadata"]!["gateway"]!["currency"]);
        }
    }

    [Fact]
    public async Task Databricks_rejects_a_workspace_that_is_not_a_hostname_label()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream request expected."), "workspace.example/other");
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "databricks/text", false).ToJsonString(), Key("databricks"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task DeepInfra_uses_reported_cost_without_dropping_native_usage()
    {
        await using var host = await Start(sent => sent.Path == "/v1/models" ? FixtureHost.Json("""{"data":[]}""") : FixtureHost.Json("""
            {"id":"chat_1","object":"chat.completion","created":1,"model":"text","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,"estimated_cost":"0.0123"},"diagnostics":{"future":true}}
            """));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "deepinfra/text", false).ToJsonString(), Key("deepinfra"));
        var body = await Body(response);
        Assert.Equal("0.0123", (string?)body["usage"]!["estimated_cost"]);
        Assert.Equal(0.0123m, (decimal?)body["metadata"]!["gateway"]!["cost"]);
        Assert.True((bool?)body["diagnostics"]!["future"]);
    }

    [Fact]
    public async Task DeepInfra_images_support_primitive_and_OpenAI_routes_without_forwarding_credentials_to_assets()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/inference/Bria/enhance" => Authed(sent, "deepinfra", FixtureHost.Json($$"""{"images":["https://media.example/image.png"],"diagnostics":{{Raw}}}""")),
            "/image.png" => ImageAsset(sent),
            "/v1/images/generations" => Authed(sent, "deepinfra", FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"AQID"}],"diagnostics":{{Raw}}}""")),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var primitive = await host.PostAsync("/api/images", $$$"""
            {"model":"deepinfra/Bria/enhance","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"deepinfra":{"bria_enhance":{"preserve_alpha":false,"vendor_field":{{{Raw}}} },"model":"ignored"} } }
            """, Key("deepinfra"));
        var image = await Body(primitive);
        Assert.Equal(Raw, image["providerMetadata"]!["deepinfra"]!["diagnostics"]!.ToJsonString());
        var sent = Assert.Single(host.Requests, item => item.Path == "/v1/inference/Bria/enhance");
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body!["image"]);
        Assert.False((bool?)sent.Body["preserve_alpha"]);
        Assert.Equal(Raw, sent.Body["vendor_field"]!.ToJsonString());
        Assert.Null(sent.Body["model"]);
        Assert.Null(sent.Body["bria_enhance"]);

        using var native = await host.PostAsync("/v1/images/generations", """{"model":"deepinfra/vendor/image","prompt":"a wave","stream":true}""", Key("deepinfra"));
        var wire = await GatewayTests.Success(native);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains(Raw, wire);
    }

    [Fact]
    public async Task DeepInfra_audio_preserves_native_payloads_and_frames_batch_transcription()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/audio/speech" when (string?)sent.Body!["stream_format"] == "sse" => Authed(sent, "deepinfra", FixtureHost.Sse(
                """{"type":"speech.audio.delta","audio":"AQID"}""", $$"""{"type":"speech.audio.done","usage":{"input_tokens":2},"diagnostics":{{Raw}}}""")),
            "/v1/audio/speech" => Authed(sent, "deepinfra", Binary("audio/wav")),
            "/v1/inference/vendor/whisper" or "/v1/audio/transcriptions" => Authed(sent, "deepinfra", FixtureHost.Json($$"""{"text":"hello","language":"en","segments":[{"text":"hello","start":0,"end":1.0}],"diagnostics":{{Raw}}}""")),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"deepinfra/vendor/speech","input":"hi","stream_format":"sse","deepinfra":{"vendor_field":{{Raw}}} }
            """, Key("deepinfra"));
        var speechWire = await GatewayTests.Success(speech);
        Assert.Contains("speech.audio.delta", speechWire);
        Assert.Contains(Raw, speechWire);
        var audio = Assert.Single(host.Requests);
        Assert.Equal(Raw, audio.Body!["vendor_field"]!.ToJsonString());

        using var sdk = await host.PostAsync("/api/transcriptions", $$$"""
            {"model":"deepinfra/vendor/whisper","audio":"AQID","mediaType":"audio/wav","providerOptions":{"deepinfra":{"vendor_field":{{{Raw}}} } } }
            """, Key("deepinfra"));
        Assert.Equal(Raw, (await Body(sdk))["providerMetadata"]!["deepinfra"]!["diagnostics"]!.ToJsonString());
        var transcription = Assert.Single(host.Requests, item => item.Path.Contains("/inference/", StringComparison.Ordinal));
        Assert.Contains("name=audio", transcription.RawBody);
        Assert.Contains(Raw, transcription.RawBody);

        using var form = new MultipartFormDataContent { { new StringContent("deepinfra/vendor/whisper"), "model" },
            { new StringContent("true"), "stream" }, { new ByteArrayContent([1, 2, 3]), "file", "clip.wav" } };
        using var native = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = form };
        native.Headers.Add(Key("deepinfra").Item1, Key("deepinfra").Item2);
        using var reply = await host.Client.SendAsync(native);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(reply));
    }

    [Fact]
    public async Task DeepInfra_video_polls_with_a_gateway_handle_and_preserves_job_diagnostics()
    {
        var polls = 0;
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/videos" => Authed(sent, "deepinfra", FixtureHost.Json("""{"id":"vid_1","status":"queued"}""")),
            "/v1/videos/vid_1" => Authed(sent, "deepinfra", FixtureHost.Json(Interlocked.Increment(ref polls) == 1
                ? """{"id":"vid_1","status":"running"}""" : $$"""{"id":"vid_1","status":"completed","diagnostics":{{Raw}}}""")),
            "/v1/videos/vid_1/content" => Authed(sent, "deepinfra", Binary("video/mp4")),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$$"""
            {"model":"deepinfra/lab/custom-video","prompt":"waves","duration":4,"providerOptions":{"deepinfra":{"extra_body":{"vendor_field":{{{Raw}}},"model":"ignored"},"negative_prompt":"rain"} } }
            """, Key("deepinfra"));
        var operation = (string)(await Body(start))["operation"]!;
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Raw, sent.Body!["vendor_field"]!.ToJsonString());
        Assert.Equal("lab/custom-video", (string?)sent.Body["model"]);
        Assert.Equal(4, (int?)sent.Body["seconds"]);
        Assert.Null(sent.Body["extra_body"]);
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key("deepinfra"));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key("deepinfra"));
        var result = await Body(completed);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(Raw, result["providerMetadata"]!["deepinfra"]!["diagnostics"]!.ToJsonString());
        Assert.Equal("deepinfra/lab/custom-video", (string?)result["response"]!["modelId"]);
    }

    [Theory]
    [InlineData("/api/decisions", "flag", """{"model":"deepinfra/system-one","state":[{"type":"text","text":"evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}}}""")]
    [InlineData("/v1/decisions", "question-0", """{"model":"deepinfra/system-one","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"}]}""")]
    public async Task DeepInfra_decisions_map_boolean_answers_and_preserve_native_metadata(string route, string question, string payload)
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal("/v1/decisions", sent.Path);
            Assert.Equal("evidence", (string?)sent.Body!["state"]);
            Assert.Equal("noul", (string?)sent.Body["questions"]![question]!["type"]);
            return Authed(sent, "deepinfra", FixtureHost.Json($$$"""
                {"model":"system-one","answers":{"{{{question}}}":{"type":"noul","noul":0.9}},"usage":{"input_tokens":4,"output_tokens":0},"future":{{{Raw}}}}
                """));
        });
        using var response = await host.PostAsync(route, payload, Key("deepinfra"));
        var result = await Body(response);
        Assert.Equal(Raw, result["providerMetadata"]!["deepinfra"]!["future"]!.ToJsonString());
        Assert.Equal(0.9, (double?)(route == "/api/decisions" ? result["answers"]!["flag"] : result["answers"]![0])!["probability"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, string workspace = "fixture-workspace")
        => FixtureHost.StartAsync(upstream, caRouterDatabricksDeepInfra: true, configure: services => services.AddStreaikReferences(),
            configureHost: builder => builder.Configuration["Providers:databricks:Endpoint"] = workspace);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Authed(FixtureHost.UpstreamRequest sent, string provider, HttpResponseMessage reply)
    {
        Assert.Equal($"Bearer {Key(provider).Item2}", sent.Headers["Authorization"]);
        return reply;
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };

    private static HttpResponseMessage ImageAsset(FixtureHost.UpstreamRequest sent)
    {
        Assert.Equal("media.example", sent.Host);
        Assert.DoesNotContain("Authorization", sent.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        return Binary("image/png");
    }
}
