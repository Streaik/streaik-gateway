using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Fortytwo;
using Streaik.Providers.GooseAI;
using Streaik.Providers.HiNow;

namespace Streaik.Gateway.Tests;

public sealed class FortytwoGooseAIHiNowTests
{
    private static readonly (string, string) Fortytwo = ("x-fortytwo-key", "fortytwo-fixture");
    private static readonly (string, string) Goose = ("x-gooseai-key", "goose-fixture");
    private static readonly (string, string) HiNow = ("x-hinow-key", "hinow-fixture");
    private const string ChatPath = "/v1/chat/completions";
    private const string GoosePath = "/v1/engines/engine/completions";
    private const string Trace = """{"route":[true,2,null],"details":{"label":"native"}}""";
    private const string Catalog = """
        {"data":[{"id":"org/Chat","type":"chat","cost":{"type":"mtoken","input":2,"output":4},"context_window":16000,"max_output_tokens":2000},
        {"id":"embed","endpoint":"/v1/embeddings"},{"id":"paint","type":"image"},{"id":"read","type":"tts"},
        {"id":"listen","endpoint":"/v1/audio/transcriptions"},{"id":"move","type":"video"}]}
        """;

    [Fact]
    public async Task Models_discover_native_ids_and_hinow_catalog_is_partitioned_by_key()
    {
        await using var host = await Start(r => (r.Host, r.Path, r.Headers.GetValueOrDefault("Authorization")) switch
        {
            ("api.fortytwo.network", "/v1/models", "Bearer fortytwo-fixture") => FixtureHost.Json("""{"data":[{"id":"swarm","name":"Swarm","owned_by":"Fortytwo"}]}"""),
            ("api.goose.ai", "/v1/engines", "Bearer goose-fixture") => FixtureHost.Json("""{"data":[{"id":"engine","name":"Engine","owner":"GooseAI"}]}"""),
            ("api.hinow.ai", "/v1/models", "Bearer hinow-fixture") => FixtureHost.Json(Catalog),
            ("api.hinow.ai", "/v1/models", "Bearer other-fixture") => FixtureHost.Json("""{"data":[{"id":"private-chat","type":"chat"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {r.Host} {r.Path}")
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("hinow/", await GatewayTests.Success(unkeyed));
        Assert.Empty(host.Requests);
        using var first = await host.GetAsync("/v1/models", Fortytwo, Goose, HiNow);
        var models = (await Body(first))["data"]!.AsArray();
        var chat = Model("hinow/org/Chat", "language");
        Assert.Equal(0.000002m, (decimal?)chat["pricing"]!["input"]);
        Assert.Equal(16_000, (int?)chat["context_window"]);
        Assert.Equal(2_000, (int?)chat["max_tokens"]);
        Model("fortytwo/swarm", "language"); Model("gooseai/engine", "language");
        Model("hinow/embed", "embedding"); Model("hinow/paint", "image"); Model("hinow/read", "speech");
        Model("hinow/listen", "transcription"); Model("hinow/move", "video");
        using var other = await host.GetAsync("/v1/models", (HiNow.Item1, "other-fixture"));
        var isolated = await GatewayTests.Success(other);
        Assert.Contains("hinow/private-chat", isolated);
        Assert.DoesNotContain("hinow/org/Chat", isolated);

        JsonNode Model(string id, string type) => Assert.Single(models, model => (string?)model?["id"] == id && (string?)model?["type"] == type)!;
    }

    [Theory]
    [InlineData("fortytwo", "swarm", "/v1/chat/completions", false)]
    [InlineData("fortytwo", "swarm", "/v1/responses", false)]
    [InlineData("fortytwo", "swarm", "/v1/messages", true)]
    [InlineData("fortytwo", "swarm", "/api/chat", true)]
    [InlineData("hinow", "org/Chat", "/v1/chat/completions", false)]
    [InlineData("hinow", "org/Chat", "/v1/responses", true)]
    public async Task Compatible_chat_preserves_options_and_reuses_protocol_bridges(string provider, string model, string route, bool stream)
    {
        var credentials = provider == "hinow" ? HiNow : Fortytwo;
        await using var host = await Start(r =>
        {
            Assert.Equal(provider == "hinow" ? "api.hinow.ai" : "api.fortytwo.network", r.Host);
            Assert.Equal("Bearer " + credentials.Item2, r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return FixtureHost.Json(Catalog);
            Assert.Equal(ChatPath, r.Path);
            Assert.Equal(stream, r.Stream);
            Assert.Equal(model, (string?)r.Body!["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), r.Body["vendor_controls"]));
            return stream
                ? EventStream($$"""{"id":"chat-1","model":"{{model}}","choices":[{"index":0,"delta":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"vendor_result":{{Trace}}}""", "[DONE]")
                : FixtureHost.Json($$"""{"id":"chat-1","model":"{{model}}","choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"vendor_result":{{Trace}}}""");
        });
        var qualified = $"{provider}/{model}";
        var request = route switch
        {
            "/v1/responses" => $$$$"""{"model":"{{{{qualified}}}}","stream":{{{{Bool(stream)}}}},"input":"hello","{{{{provider}}}}":{"vendor_controls":{{{{Trace}}}}}}""",
            "/v1/messages" => $$$$"""{"model":"{{{{qualified}}}}","max_tokens":32,"stream":true,"messages":[{"role":"user","content":"hello"}],"{{{{provider}}}}":{"vendor_controls":{{{{Trace}}}}}}""",
            "/api/chat" => $$$$"""{"model":"{{{{qualified}}}}","id":"chat","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"{{{{provider}}}}":{"vendor_controls":{{{{Trace}}}}}}}""",
            _ => $$$$"""{"model":"{{{{qualified}}}}","messages":[{"role":"user","content":"hello"}],"{{{{provider}}}}":{"vendor_controls":{{{{Trace}}}}}}"""
        };
        using var response = await host.PostAsync(route, request, credentials);
        var result = await GatewayTests.Success(response);
        Assert.Contains("answer", result);
        if (route is ChatPath or "/api/chat") Assert.Contains("vendor_result", result);
        Assert.Single(host.Requests, r => r.Path == ChatPath);
    }

    [Fact]
    public async Task Goose_maps_multiple_choices_and_retains_native_sampling_logprobs_and_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(GoosePath, r.Path);
            Assert.Equal("Bearer goose-fixture", r.Headers["Authorization"]);
            Assert.Equal("latest\nprompt", (string?)r.Body!["prompt"]);
            Assert.Equal(12, (int?)r.Body["max_tokens"]);
            Assert.Equal(2, (int?)r.Body["n"]);
            Assert.Equal(3, (int?)r.Body["logprobs"]);
            Assert.Equal(8, (int?)r.Body["top_k"]);
            Assert.Null(r.Body["messages"]);
            return FixtureHost.Json($$$"""
                {"id":"native-id","object":"text_completion","created":100,"vendor_result":{{{Trace}}},"choices":[
                {"index":0,"text":"alpha","finish_reason":"stop","logprobs":{"tokens":["alpha"],"token_logprobs":[-0.1]}},
                {"index":1,"text":"beta","finish_reason":"length"}],"usage":{"prompt_tokens":3,"completion_tokens":2}}
                """);
        });
        using var response = await host.PostAsync(ChatPath, """
            {"model":"gooseai/engine","messages":[{"role":"user","content":"ignore this"},{"role":"assistant","content":"older"},
             {"role":"user","content":[{"type":"text","text":"latest"},{"type":"text","text":"prompt"}]}],"max_completion_tokens":12,"n":2,
             "gooseai":{"top_k":8,"logprobs":3,"prompt":"cannot override"}}
            """, Goose);
        var result = await Body(response);
        Assert.Equal("native-id", (string?)result["id"]);
        Assert.Equal("gooseai/engine", (string?)result["model"]);
        Assert.Equal("alpha", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal("alpha", (string?)result["choices"]![0]!["logprobs"]!["tokens"]![0]);
        Assert.Equal(1, (int?)result["choices"]![1]!["index"]);
        Assert.Equal("length", (string?)result["choices"]![1]!["finish_reason"]);
        Assert.Equal(5, (int?)result["usage"]!["total_tokens"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), result["vendor_result"]));
    }

    [Theory]
    [InlineData(ChatPath)]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    [InlineData("/api/chat")]
    public async Task Goose_bridges_sse_to_existing_client_protocols(string route)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(GoosePath, r.Path);
            Assert.True(r.Stream);
            Assert.Equal("hello", (string?)r.Body!["prompt"]);
            return EventStream("""{"id":"g","choices":[{"index":0,"text":"answer","finish_reason":null}]}""",
                """{"id":"g","choices":[{"index":0,"text":"","finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""", "[DONE]");
        });
        var request = route switch
        {
            "/v1/responses" => """{"model":"gooseai/engine","input":"hello","stream":true}""",
            "/v1/messages" => """{"model":"gooseai/engine","messages":[{"role":"user","content":"hello"}],"max_tokens":32,"stream":true}""",
            "/api/chat" => """{"model":"gooseai/engine","id":"chat","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"model":"gooseai/engine","messages":[{"role":"user","content":"hello"}],"stream":true}"""
        };
        using var response = await host.PostAsync(route, request, Goose);
        var output = await GatewayTests.Success(response);
        Assert.Contains("answer", output);
        Assert.Contains(route switch { "/v1/responses" => "response.completed", "/v1/messages" => "message_stop", _ => "[DONE]" }, output);
    }

    [Fact]
    public async Task Goose_rejects_unsupported_inputs_before_calling_upstream_and_handles_native_sse_errors()
    {
        await using var host = await Start(r => EventStream("""{"error":{"message":"goose-fixture must not leak"}}"""));
        using var unsupported = await host.PostAsync(ChatPath, """
            {"model":"gooseai/engine","messages":[{"role":"user","content":"hello"}],"response_format":{"type":"json_object"}}
            """, Goose);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);
        using var failed = await host.PostAsync(ChatPath, """
            {"model":"gooseai/engine","messages":[{"role":"user","content":"hello"}],"stream":true}
            """, Goose);
        var output = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("goose-fixture", output);
        Assert.DoesNotContain("[DONE]", output);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task HiNow_handles_embeddings_image_edits_and_chat_images_with_raw_metadata()
    {
        await using var host = await Start(r =>
        {
            if (r.Host == "assets.example")
            {
                Assert.DoesNotContain("Authorization", r.Headers.Keys);
                return Bytes("image/png");
            }
            Assert.Equal("api.hinow.ai", r.Host);
            Assert.Equal("Bearer hinow-fixture", r.Headers["Authorization"]);
            return r.Path switch
            {
                "/v1/models" => FixtureHost.Json(Catalog),
                "/v1/embeddings" => FixtureHost.Json($$$"""{"model":"embed","data":[{"index":0,"object":"embedding","embedding":[0.4]}],"usage":{"prompt_tokens":1,"total_tokens":1},"vendor_result":{{{Trace}}}}"""),
                "/v1/images" => FixtureHost.Json($$$"""{"data":{"url":"https://assets.example/generated.png?sig=private"},"api_key":"hinow-fixture","vendor_result":{{{Trace}}}}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"hinow/embed","values":["text"],"providerOptions":{"hinow":{"vendor_controls":{"item":true}}}}
            """, HiNow);
        Assert.Contains("vendor_result", await GatewayTests.Success(embedding));
        Assert.True((bool?)Assert.Single(host.Requests, r => r.Path == "/v1/embeddings").Body!["vendor_controls"]!["item"]);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"hinow/paint","prompt":"edit","size":"1536x1024","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true,
             "hinow":{"parameters":{"native_style":{"preset":[1,null]}}}}
            """, HiNow);
        var image = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", image);
        Assert.Contains("vendor_result", image);
        Assert.DoesNotContain("sig=private", image);
        Assert.DoesNotContain("hinow-fixture", image);
        var editBody = Assert.Single(host.Requests, r => r.Path == "/v1/images").Body!;
        Assert.Equal("data:image/png;base64,AQID", (string?)editBody["images"]![0]);
        Assert.Equal("3:2", (string?)editBody["parameters"]!["aspect_ratio"]);
        Assert.Equal(1, (int?)editBody["parameters"]!["native_style"]!["preset"]![0]);
        Assert.False((bool?)editBody["async"]);

        using var chat = await host.PostAsync("/api/chat", """
            {"model":"hinow/paint","id":"chat","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"draw"}]}]}
            """, HiNow);
        var output = await GatewayTests.Success(chat);
        Assert.Contains("data:image/png;base64,AQID", output);
        Assert.Contains("vendor_result", output);
    }

    [Fact]
    public async Task HiNow_preserves_speech_and_transcription_metadata_and_completes_openai_sse()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer hinow-fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/audio/speech")
            {
                Assert.Equal("read", (string?)r.Body!["model"]);
                Assert.Equal("hello", (string?)r.Body["input"]);
                Assert.Equal("wav", (string?)r.Body["output_format"]);
                Assert.False((bool?)r.Body["async"]);
                return FixtureHost.Json($$$"""{"data":{"audio_url":"data:audio/wav;base64,AQID"},"vendor_result":{{{Trace}}}}""");
            }
            Assert.Equal("/v1/audio/transcriptions", r.Path);
            Assert.Contains("name=file", r.RawBody);
            Assert.Contains("listen", r.RawBody);
            Assert.Contains("en", r.RawBody);
            Assert.DoesNotContain("name=stream", r.RawBody);
            return FixtureHost.Json($$$"""{"text":"hello there","duration":1.25,"vendor_result":{{{Trace}}}}""");
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"hinow/read","text":"hello","outputFormat":"wav"}""", HiNow);
        var audio = await Body(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), audio["providerMetadata"]!["hinow"]!["vendor_result"]));

        using var speechSse = await host.PostAsync("/v1/audio/speech", """
            {"model":"hinow/read","input":"hello","voice":"v","response_format":"wav","stream_format":"sse"}
            """, HiNow);
        Assert.Contains("AQID", await GatewayTests.Success(speechSse));

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"hinow/listen","audio":"AQID","mediaType":"audio/wav","providerOptions":{"hinow":{"language":"en","custom":{"words":true}}}}
            """, HiNow);
        var result = await Body(transcript);
        Assert.Equal("hello there", (string?)result["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), result["providerMetadata"]!["hinow"]!["vendor_result"]));
        Assert.Contains("name=custom", Assert.Single(host.Requests, r => r.Path == "/v1/audio/transcriptions").RawBody);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "sample.wav");
        form.Add(new StringContent("hinow/listen"), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("true"), "stream");
        using var transcriptionSse = await host.PostFormAsync("/v1/audio/transcriptions", form, HiNow);
        var frames = await GatewayTests.Success(transcriptionSse);
        Assert.Contains("transcript.text.delta", frames);
        Assert.Contains("transcript.text.done", frames);
        Assert.Contains("hello there", frames);
    }

    [Theory]
    [InlineData("read", """{"type":"text","text":"hello"}""", "/v1/audio/speech", "data:audio/wav;base64,AQID")]
    [InlineData("listen", """{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}""", "/v1/audio/transcriptions", "hello there")]
    public async Task HiNow_catalog_routes_audio_models_on_vercel_chat(string model, string part, string endpoint, string expected)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer hinow-fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return FixtureHost.Json(Catalog);
            Assert.Equal(endpoint, r.Path);
            if (model == "read")
            {
                Assert.Equal("hello", (string?)r.Body!["input"]);
                Assert.Equal("fixture-style", (string?)r.Body["style"]);
                return FixtureHost.Json("""{"data":{"audio_url":"data:audio/wav;base64,AQID"},"vendor_result":{"ok":true}}""");
            }
            Assert.Contains("name=file", r.RawBody);
            return FixtureHost.Json("""{"text":"hello there","vendor_result":{"ok":true}}""");
        });
        using var response = await host.PostAsync("/api/chat", $$$$"""
            {"model":"hinow/{{{{model}}}}","id":"chat","messages":[{"id":"u","role":"user","parts":[{{{{part}}}}]}],
             "providerMetadata":{"hinow":{"style":"fixture-style"}}}
            """, HiNow);
        var result = await GatewayTests.Success(response);
        Assert.Contains(expected, result);
        Assert.Contains("vendor_result", result);
        Assert.Single(host.Requests, r => r.Path == endpoint);
    }

    [Fact]
    public async Task HiNow_video_tracks_pending_completed_and_failed_jobs_without_leaking_signed_urls()
    {
        var checks = 0;
        await using var host = await Start(r =>
        {
            if (r.Host == "assets.example")
            {
                Assert.DoesNotContain("Authorization", r.Headers.Keys);
                return Bytes("video/mp4");
            }
            Assert.Equal("Bearer hinow-fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/videos")
            {
                Assert.Equal("move", (string?)r.Body!["model"]);
                Assert.Equal("animate", (string?)r.Body["prompt"]);
                Assert.True((bool?)r.Body["async"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), r.Body["vendor_controls"]));
                return FixtureHost.Json("""{"data":{"job_id":"job-1","status":"queued"}}""");
            }
            Assert.Equal("/v1/media/jobs/job-1", r.Path);
            return Interlocked.Increment(ref checks) switch
            {
                1 => FixtureHost.Json("""{"data":{"status":"running"}}"""),
                2 => FixtureHost.Json($$$"""{"data":{"status":"succeeded","result":{"video_url":"https://assets.example/result.mp4?sig=private"}},"vendor_result":{{{Trace}}}}"""),
                _ => FixtureHost.Json("""{"data":{"status":"failed","error":{"message":"render failed"}}}""")
            };
        });
        using var start = await host.PostAsync("/api/videos", $$$$"""
            {"model":"hinow/move","prompt":"animate","duration":4,"providerOptions":{"hinow":{"vendor_controls":{{{{Trace}}}},"model":"other","async":false}}}
            """, HiNow);
        var operation = (string?)(await Body(start))["operation"];
        var path = $"/api/videos/{operation}";
        using var pending = await host.GetAsync(path, HiNow);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync(path, HiNow);
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), result["providerMetadata"]!["hinow"]!["vendor_result"]));
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        using var failed = await host.GetAsync(path, HiNow);
        Assert.Equal("render failed", (string?)(await Body(failed))["error"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddFortytwo().AddGooseAI().AddHiNow(),
            additionalHttpClients: ["fortytwo", "gooseai", "hinow", "hinow-assets"]);

    private static string Bool(bool value) => value ? "true" : "false";
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Bytes(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
    private static HttpResponseMessage EventStream(params string[] data)
        => new(HttpStatusCode.OK) { Content = new StringContent(string.Concat(data.Select(frame => $"data: {frame}\n\n")), Encoding.UTF8, "text/event-stream") };
}
