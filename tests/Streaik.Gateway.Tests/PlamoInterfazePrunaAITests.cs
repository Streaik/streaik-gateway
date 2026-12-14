using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Streaik.Providers.Interfaze;
using Streaik.Providers.PrunaAI;

namespace Streaik.Gateway.Tests;

public sealed class PlamoInterfazePrunaAITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private static readonly (string, string) Plamo = ("X-Plamo-Key", "plamo-fixture"),
        Interfaze = ("X-Interfaze-Key", "interfaze-fixture"), Pruna = ("X-PrunaAI-Key", "pruna-fixture");
    private const string Info = "{\"future\":{\"values\":[null,false,3]}}";

    [Fact]
    public async Task Discovery_requires_provider_credentials_and_preserves_model_types_and_pricing()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.platform.preferredai.jp" => FixtureHost.Reply(request),
            "api.interfaze.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/audio","name":"Multimodal","context_length":8192,"pricing":{"prompt":"0.000002","completion":0.000004,"input_cache_read":"0.000001"}}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("prunaai/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Plamo, Interfaze, Pruna);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)models["plamo/vendor/Model"]!["type"]);
        Assert.Equal(0.000001m, (decimal?)models["interfaze/vendor/audio"]!["pricing"]!["input_cache_read"]);
        Assert.Equal("image", (string?)models["prunaai/p-image-edit"]!["type"]);
        Assert.Equal("video", (string?)models["prunaai/wan-i2v"]!["type"]);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
        Assert.Equal("Bearer " + Plamo.Item2, host.Requests.Single(request => request.Host == "api.platform.preferredai.jp").Headers["Authorization"]);
        Assert.Equal("Bearer " + Interfaze.Item2, host.Requests.Single(request => request.Host == "api.interfaze.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Vercel, true)]
    public async Task Plamo_uses_native_chat_and_preserves_protocol_and_scoped_extensions(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var request = GatewayTests.Request(route, "plamo/vendor/Model", stream);
        var options = JsonNode.Parse("""{"plamo":{"vendor_option":{"items":[null,0,false]},"model":"other","stream":false,"authorization":"fake"}}""");
        request[route == Vercel ? "providerMetadata" : "providerOptions"] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Plamo, Interfaze);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(("api.platform.preferredai.jp", Chat, stream), (upstream.Host, upstream.Path, upstream.Stream));
        Assert.Equal("Bearer " + Plamo.Item2, upstream.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal("[null,0,false]", upstream.Body["vendor_option"]!["items"]!.ToJsonString());
        Assert.Null(upstream.Body["authorization"]);
        Assert.False(upstream.Headers.ContainsKey(Interfaze.Item1));
    }

    [Fact]
    public async Task Interfaze_native_chat_maps_openai_audio_and_does_not_rewrite_native_precontext()
    {
        await using var host = await Start(_ => FixtureHost.Sse(Chunk("<precontext>", null), Chunk("example", "stop"), "[DONE]"));
        using var response = await host.PostAsync(Chat, """
            {"model":"interfaze/vendor/chat","stream":true,"messages":[{"role":"user","content":[{"type":"text","text":"listen"},
            {"type":"input_audio","input_audio":{"format":"mp3","data":"AQID"}}]}],"interfaze":{"native_option":[null,3]}}
            """, Interfaze);
        Assert.Contains("precontext", await GatewayTests.Success(response));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("true", upstream.Headers["x-show-additional-info"]);
        var attachment = upstream.Body!["messages"]![0]!["content"]![1]!;
        Assert.Equal("file", (string?)attachment["type"]);
        Assert.Equal("data:audio/mpeg;base64,AQID", (string?)attachment["file"]!["file_data"]);
        Assert.Equal("[null,3]", upstream.Body["native_option"]!.ToJsonString());
    }

    [Theory]
    [InlineData(Messages, false, "mcp_tool_result")]
    [InlineData(Messages, true, "mcp_tool_result")]
    [InlineData(Responses, false, "mcp_call")]
    [InlineData(Responses, true, "mcp_call")]
    [InlineData(Vercel, true, "tool-output-available")]
    public async Task Interfaze_precontext_is_a_completed_provider_executed_tool(string route, bool stream, string marker)
    {
        const string task = """{"name":"extract","result":{"native":[null,7]},"extra":"kept"}""";
        await using var host = await Start(request => request.Stream
            ? FixtureHost.Sse(Chunk("before <pre", null), Chunk("context>" + task[..14], null), Chunk(task[14..] + "</precontext> after", "stop"), "[DONE]")
            : FixtureHost.Json(Completion("before after", task)));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "interfaze/vendor/chat", stream).ToJsonString(), Interfaze);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(marker, wire);
        Assert.Contains("interfaze_precontext_", wire);
        Assert.Contains("kept", wire);
        Assert.Contains("before", wire);
        Assert.Contains("after", wire);
        Assert.DoesNotContain("<precontext>", wire);
    }

    [Theory]
    [InlineData(Vercel)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    public async Task Interfaze_replays_conversation_without_resubmitting_gateway_activity_as_client_tool_calls(string route)
    {
        const string activity = "interfaze_precontext_cba";
        await using var host = await Start(request =>
        {
            var history = request.Body!["messages"]!.ToJsonString();
            Assert.Contains("previous answer", history);
            Assert.DoesNotContain(activity, history);
            return FixtureHost.Reply(request);
        });
        var request = route switch
        {
            Vercel => $$$"""{"model":"interfaze/vendor/chat","messages":[{"id":"a","role":"assistant","parts":[{"type":"text","text":"previous answer"},{"type":"dynamic-tool","toolCallId":"{{{activity}}}","toolName":"extract","providerExecuted":true,"state":"output-available","input":{},"output":{"value":7}}]},{"id":"u","role":"user","parts":[{"type":"text","text":"continue"}]}]}""",
            Messages => $$$"""{"model":"interfaze/vendor/chat","max_tokens":32,"messages":[{"role":"assistant","content":[{"type":"mcp_tool_use","id":"{{{activity}}}","server_name":"interfaze","name":"extract","input":{}},{"type":"mcp_tool_result","tool_use_id":"{{{activity}}}","content":"7"},{"type":"text","text":"previous answer"}]},{"role":"user","content":"continue"}]}""",
            _ => $$"""{"model":"interfaze/vendor/chat","input":[{"type":"mcp_call","id":"{{activity}}","name":"extract","server_label":"interfaze","arguments":"{}","output":"7"},{"role":"assistant","content":[{"type":"output_text","text":"previous answer"}]},{"role":"user","content":"continue"}]}"""
        };
        using var response = await host.PostAsync(route, request, Interfaze);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Interfaze_transcription_preserves_timestamps_raw_diagnostics_and_streams_one_completed_task()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.interfaze.ai", Chat, false), (request.Host, request.Path, request.Stream));
            Assert.Equal("<task>speech_to_text</task>", (string?)request.Body!["messages"]![0]!["content"]);
            var user = request.Body["messages"]![1]!["content"]!;
            Assert.Contains("word", (string?)user[0]!["text"]);
            Assert.Contains("Dutch", (string?)user[0]!["text"]);
            Assert.Equal("data:audio/wav;base64,AQID", (string?)user[1]!["file"]!["file_data"]);
            Assert.Equal(0.2, (double?)request.Body["temperature"]);
            return FixtureHost.Json(Completion("""{"name":"speech_to_text","result":{"text":"hello","language":"nl","chunks":[{"text":"hello","timestamp":[0.25,1]},{"text":"partial","timestamp":[1,null]}]}}"""));
        });
        using var response = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"interfaze/vendor/audio","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,
             "providerOptions":{"interfaze":{"language":"Dutch","temperature":0.2,"timestamp_granularities":["word"]}}}
            """, Interfaze);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcription_result", wire);
        Assert.Contains("partial", wire);
        Assert.Contains("0.25", wire);
        Assert.Contains("hello", wire);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("interfaze/vendor/audio"), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("Dutch"), "language");
        form.Add(new StringContent("0.2"), "temperature");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Interfaze);
        Assert.Equal("hello", (string?)(await Body(native))["words"]![0]!["word"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task PrunaAI_edit_uploads_inline_references_and_streams_result_without_leaking_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files" => PassUpload(request),
            "/v1/predictions" => Predict(request),
            "/image.png?signature=private" => Asset(request, "image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"prunaai/p-image-edit","prompt":"paint","stream":true,"images":[{"image_url":"data:image/png;base64,AQID"}],
             "mask":{"image_url":"https://assets.example.com/mask.png"},"prunaai":{"custom":{"array":[null,false]},"model":"other","prompt":"other","apikey":"other"}}
            """, Pruna);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("future", wire);
        Assert.DoesNotContain("signature=private", wire);
        Assert.DoesNotContain(Pruna.Item2, wire);
        Assert.Equal(3, host.Requests.Count);

        static HttpResponseMessage PassUpload(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(Pruna.Item2, request.Headers["apikey"]);
            Assert.Contains("name=content", request.RawBody);
            return FixtureHost.Json("""{"urls":{"get":"https://assets.example.com/reference.png"}}""");
        }

        static HttpResponseMessage Predict(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(Pruna.Item2, request.Headers["apikey"]);
            Assert.Equal("p-image-edit", request.Headers["Model"]);
            Assert.Equal("true", request.Headers["Try-Sync"]);
            var input = request.Body!["input"]!;
            Assert.Equal("paint", (string?)input["prompt"]);
            Assert.Equal("https://assets.example.com/reference.png", (string?)input["images"]![0]);
            Assert.Equal("https://assets.example.com/mask.png", (string?)input["images"]![1]);
            Assert.Equal("[null,false]", input["custom"]!["array"]!.ToJsonString());
            Assert.Null(input["model"]);
            Assert.Null(input["apikey"]);
            return FixtureHost.Json("""{"id":"image_1","status":"succeeded","generation_url":"https://assets.example.com/image.png?signature=private","future":{"value":[null,3]},"apikey":"pruna-fixture"}""");
        }
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    [InlineData(Vercel)]
    public async Task PrunaAI_video_models_never_dispatch_from_conversational_routes(string route)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Video dispatched upstream."));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "prunaai/p-video", true).ToJsonString(), Pruna);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task PrunaAI_dedicated_video_route_protects_job_reference_and_retains_native_results()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Path == "/movie.mp4") return Asset(request, "video/mp4");
            Assert.Equal(Pruna.Item2, request.Headers["apikey"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            if (request.Path == "/v1/predictions")
            {
                Assert.False(request.Headers.ContainsKey("Try-Sync"));
                Assert.Equal("wan-i2v", request.Headers["Model"]);
                Assert.Equal("16:9", (string?)request.Body!["input"]!["aspect_ratio"]);
                Assert.Equal("[null,false]", request.Body["input"]!["future"]!.ToJsonString());
                return FixtureHost.Json("""{"id":"video_id","status":"starting","trace":{"phase":0}}""");
            }
            Assert.Equal("/v1/predictions/status/video_id", request.Path);
            return FixtureHost.Json(++polls == 1 ? """{"status":"processing","trace":{"phase":1}}"""
                : polls == 2 ? """{"status":"succeeded","output_url":"https://assets.example.com/movie.mp4","trace":{"phase":2}}"""
                : """{"status":"failed","error":"prediction failed","trace":{"phase":3}}""");
        });
        using var started = await host.PostAsync("/api/videos", """
            {"model":"prunaai/wan-i2v","prompt":"animate","aspectRatio":"16:9","providerOptions":{"prunaai":{"future":[null,false]}}}
            """, Pruna);
        var job = await Body(started);
        Assert.Equal(0, (int?)job["providerMetadata"]!["prunaai"]!["trace"]!["phase"]);
        var operation = (string)job["operation"]!;
        Assert.DoesNotContain("video_id", operation);
        Assert.StartsWith("prunaai/", operation);
        var path = "/api/videos/" + operation;
        using var pending = await host.GetAsync(path, Pruna);
        Assert.Equal(1, (int?)(await Body(pending))["providerMetadata"]!["prunaai"]!["trace"]!["phase"]);
        using var completed = await host.GetAsync(path, Pruna);
        Assert.Equal("AQID", (string?)(await Body(completed))["videos"]![0]!["data"]);
        using var failed = await host.GetAsync(path, Pruna);
        Assert.Equal("prediction failed", (string?)(await Body(failed))["error"]);
        using var tampered = await host.GetAsync(path + "invalid", Pruna);
        Assert.Equal(HttpStatusCode.NotFound, tampered.StatusCode);
        Assert.Equal(3, polls);
    }

    [Fact]
    public async Task PrunaAI_image_turn_uses_existing_inline_media_adapter()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/predictions" => FixtureHost.Json("""{"id":"image_1","status":"succeeded","generation_url":"https://assets.example.com/image.png","future":{"value":[null,3]}}"""),
            "/image.png" => Asset(request, "image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "prunaai/p-image", true).ToJsonString(), Pruna);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"type\":\"file\"", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("future", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task PrunaAI_image_polling_respects_request_cancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/predictions", request.Path);
            started.TrySetResult();
            return FixtureHost.Json("""{"id":"pending_1","status":"processing"}""");
        });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations")
        {
            Content = new StringContent("""{"model":"prunaai/p-image","prompt":"paint"}""", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Pruna.Item1, Pruna.Item2);
        var response = host.Client.SendAsync(request, ct.Token);
        await started.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddPlamo().AddInterfaze().AddPrunaAI().AddStreaikReferences(),
            additionalHttpClients: ["plamo", "interfaze", "prunaai", "prunaai-assets"]);

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.Equal("assets.example.com", request.Host);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("apikey"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    }

    private static string Chunk(string content, string? finish) => $$"""
        {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[{"index":0,"delta":{"content":{{JsonSerializer.Serialize(content)}}},"finish_reason":{{JsonSerializer.Serialize(finish)}}}]}
        """;

    private static string Completion(string content, string? task = null) => $$"""
        {"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":{{JsonSerializer.Serialize(content)}}},"finish_reason":"stop"}],"trace":{{Info}},"precontext":{{task ?? "null"}}}
        """;

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
