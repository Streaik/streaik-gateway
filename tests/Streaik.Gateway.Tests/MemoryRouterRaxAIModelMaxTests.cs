using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.MemoryRouter;
using Streaik.Providers.ModelMax;
using Streaik.Providers.RaxAI;

namespace Streaik.Gateway.Tests;

public sealed class MemoryRouterRaxAIModelMaxTests
{
    private const string Memory = "memoryrouter", Rax = "raxai", Max = "modelmax";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Images = "/v1/images/generations", Videos = "/api/videos";
    private const string Native = """{"nested":[null,false,9007199254740993,{"empty":[]}]}""";
    private const string Catalog = """{"data":[{"id":"vendor/model"},{"id":"custom/paint","type":"image"},{"id":"google/veo-3"}]}""";
    private const string Queue = "/v1/queue/google%2Fveo-3";

    [Fact]
    public async Task Discovery_uses_each_native_catalog_and_requires_its_own_credential()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.memoryrouter.ai" => FixtureHost.Json("""{"default":"provider/Default","models":["provider/default","vendor/model",null,7]}"""),
            "ai.raxcore.dev" => FixtureHost.Json("""{"data":[{"id":"vendor/model","name":"Rax model","owned_by":"vendor","description":"Native description","context_length":64000,"max_output":4096}]}"""),
            "api.modelmax.io" => FixtureHost.Json(Catalog),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key(Memory), Key(Rax), Key(Max));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(6, models.Count);
        Assert.Contains("memoryrouter/provider/Default", models.Keys);
        Assert.DoesNotContain("memoryrouter/provider/default", models.Keys);
        var rax = models["raxai/vendor/model"]!;
        Assert.Equal("Rax model", (string?)rax["name"]);
        Assert.Equal("vendor", (string?)rax["owned_by"]);
        Assert.Equal("Native description", (string?)rax["description"]);
        Assert.Equal(64000, (int?)rax["context_window"]);
        Assert.Equal(4096, (int?)rax["max_tokens"]);
        Assert.Equal("image", (string?)models["modelmax/custom/paint"]!["type"]);
        Assert.Equal("video", (string?)models["modelmax/google/veo-3"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            var provider = request.Host switch { "api.memoryrouter.ai" => Memory, "ai.raxcore.dev" => Rax, _ => Max };
            Assert.Equal(provider == Rax ? "/api/v1/models" : "/v1/models", request.Path);
            AssertAuth(request, provider);
        });
    }

    [Theory]
    [InlineData(Memory, Chat, false)]
    [InlineData(Memory, Chat, true)]
    [InlineData(Memory, Responses, true)]
    [InlineData(Memory, Messages, false)]
    [InlineData(Memory, Web, true)]
    [InlineData(Rax, Chat, false)]
    [InlineData(Rax, Chat, true)]
    [InlineData(Rax, Responses, false)]
    [InlineData(Rax, Messages, true)]
    [InlineData(Rax, Web, true)]
    [InlineData(Max, Chat, false)]
    [InlineData(Max, Responses, false)]
    [InlineData(Max, Responses, true)]
    [InlineData(Max, Web, true)]
    public async Task Chat_capabilities_keep_native_options_and_response_metadata(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path.EndsWith("/models", StringComparison.Ordinal)
            ? FixtureHost.Json(Catalog)
            : stream ? FixtureHost.Sse($$"""
                {"id":"chat_fixture","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"native_result":{{Native}}}
                """, "[DONE]") : FixtureHost.Json($$"""
                {"id":"chat_fixture","object":"chat.completion","created":1,"model":"vendor/model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3},"native_result":{{Native}}}
                """));
        var request = GatewayTests.Request(route, provider + "/vendor/model", stream);
        var options = JsonNode.Parse($$"""{"{{provider}}":{"native_option":{{Native}},"model":"wrong","stream":"wrong","Authorization":"forged"},"other":{"ignored":true} }""");
        request[route == Web ? "providerMetadata" : "providerOptions"] = options;

        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_result", wire);
        Assert.Contains("9007199254740993", wire);
        var sent = Assert.Single(host.Requests, row => row.Body is not null);
        Assert.Equal(provider == Rax ? "/api" + Chat : Chat, sent.Path);
        AssertAuth(sent, provider);
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.Equal(Native, sent.Body["native_option"]!.ToJsonString());
        Assert.Null(sent.Body["Authorization"]);
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["ignored"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelMax_messages_use_the_native_messages_route(bool stream)
    {
        var message = $$"""{"id":"msg_1","type":"message","role":"assistant","model":"vendor/model","content":[{"type":"text","text":"native message"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":2},"native_result":{{Native}}}""";
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Json(Catalog)
            : stream ? FixtureHost.Sse("""{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"vendor/model","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}""",
                """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                $$"""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"native message"},"native_result":{{Native}}}""",
                """{"type":"content_block_stop","index":0}""", """{"type":"message_stop"}""") : FixtureHost.Json(message));
        var request = GatewayTests.Request(Messages, "modelmax/vendor/model", stream);
        request[Max] = JsonNode.Parse($$"""{"native_option":{{Native}},"messages":[],"max_tokens":99}""");
        using var response = await host.PostAsync(Messages, request.ToJsonString(), Key(Max));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("native message", wire);
        Assert.Contains("native_result", wire);
        var sent = Assert.Single(host.Requests, row => row.Body is not null);
        Assert.Equal(Messages, sent.Path);
        AssertAuth(sent, Max);
        Assert.Equal(Native, sent.Body!["native_option"]!.ToJsonString());
        Assert.Equal((int?)request["max_tokens"], (int?)sent.Body["max_tokens"]);
        Assert.Single(sent.Body["messages"]!.AsArray());
    }

    [Fact]
    public async Task ModelMax_images_inline_assets_and_preserve_usage_and_batch_streaming()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(Catalog),
            Images => FixtureHost.Json($$"""
                {"created":1,"data":[{"url":"https://assets.example/paint.png?sig=temporary","future":{{Native}}},
                {"url":"data:image/png;base64,BAUG"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3} }
                """),
            "/paint.png?sig=temporary" => Binary("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        const string input = """{"model":"modelmax/custom/paint","prompt":"paint","n":2,"size":"512x512","providerOptions":{"modelmax":{"model":"wrong","prompt":"wrong","future":{"value":[false,null]}}}}""";
        using var response = await host.PostAsync(Images, input, Key(Max));
        var body = await Body(response);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.Equal("BAUG", (string?)body["data"]![1]!["b64_json"]);
        Assert.Equal(Native, body["providerMetadata"]![Max]!["data"]![0]!["future"]!.ToJsonString());
        Assert.Equal(1, (int?)body["usage"]!["input_tokens"]);
        Assert.Equal(2, (int?)body["usage"]!["output_tokens"]);
        Assert.DoesNotContain("sig=", body.ToJsonString());
        var native = Assert.Single(host.Requests, row => row.Path == Images);
        Assert.Equal("custom/paint", (string?)native.Body!["model"]);
        Assert.Equal("paint", (string?)native.Body["prompt"]);
        Assert.Equal("[false,null]", native.Body["future"]!["value"]!.ToJsonString());
        AssertAuth(native, Max);
        Assert.Empty(Assert.Single(host.Requests, row => row.Host == "assets.example").Headers);

        using var sse = await host.PostAsync(Images, input.Insert(1, "\"stream\":true,"), Key(Max));
        var wire = await GatewayTests.Success(sse);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("BAUG", wire);
        Assert.All(host.Requests.Where(row => row.Path == Images), row => Assert.Null(row.Body!["stream"]));

        var downloads = host.Requests.Count(row => row.Host == "assets.example");
        using var explicitUrl = await host.PostAsync(Images, input.Insert(1, "\"response_format\":\"url\","), Key(Max));
        Assert.Equal("https://assets.example/paint.png?sig=temporary", (string?)(await Body(explicitUrl))["data"]![0]!["url"]);
        Assert.Equal(downloads, host.Requests.Count(row => row.Host == "assets.example"));

        using var web = await host.PostAsync(Web, GatewayTests.Request(Web, "modelmax/custom/paint", true).ToJsonString(), Key(Max));
        Assert.Contains("data:image/png;base64,AQID", await GatewayTests.Success(web));

        using var sdk = await host.PostAsync("/api/images", """{"model":"modelmax/custom/paint","prompt":"paint","aspectRatio":"16:9","seed":7}""", Key(Max));
        var warnings = (await Body(sdk))["warnings"]!.AsArray();
        Assert.Contains(warnings, item => (string?)item!["feature"] == "seed");
        Assert.Contains(warnings, item => (string?)item!["feature"] == "aspectRatio");

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"modelmax/custom/paint","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Key(Max));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
    }

    [Fact]
    public async Task ModelMax_video_uses_stateless_references_and_preserves_pending_and_completed_metadata()
    {
        await using var submit = await Start(request => request.Path == Queue
            ? FixtureHost.Json($$"""{"request_id":"video-1","status":"QUEUED","native":{{Native}}}""")
            : throw new InvalidOperationException(request.Path));
        using var response = await submit.PostAsync(Videos, $$"""
            {"model":"modelmax/google/veo-3","prompt":"a river","resolution":"720p","aspectRatio":"16:9","duration":5,
             "generateAudio":false,"n":2,"fps":24,"seed":7,"image":{"type":"file","mediaType":"image/png","data":"AQID"},
             "providerOptions":{"modelmax":{"prompt":"wrong","model":"wrong","authorization":"wrong","future":{{Native}},"parameters":{"seed":9,"future":{{Native}},"resolution":"wrong"} } } }
            """, Key(Max));
        var start = await Body(response);
        Assert.Equal(Native, start["providerMetadata"]![Max]!["native"]!.ToJsonString());
        Assert.Equal(2, start["warnings"]!.AsArray().Count);
        var operation = (string)start["operation"]!;
        var posted = Assert.Single(submit.Requests);
        AssertAuth(posted, Max);
        Assert.Equal("a river", (string?)posted.Body!["prompt"]);
        Assert.Null(posted.Body["model"]);
        Assert.Null(posted.Body["authorization"]);
        var parameters = posted.Body["parameters"]!;
        Assert.Equal(Native, parameters["future"]!.ToJsonString());
        Assert.Equal("720p", (string?)parameters["resolution"]);
        Assert.Equal("16:9", (string?)parameters["aspect_ratio"]);
        Assert.Equal("AQID", (string?)parameters["image"]);
        Assert.Equal(5, (int?)parameters["duration_seconds"]);
        Assert.Equal(2, (int?)parameters["sample_count"]);
        Assert.False((bool?)parameters["generate_audio"]);
        Assert.Equal(9, (int?)parameters["seed"]);

        var hits = 0;
        await using var poll = await Start(request => request.Path switch
        {
            Queue + "/requests/video-1/status" when Interlocked.Increment(ref hits) == 1 => FixtureHost.Json($$"""{"status":"IN_PROGRESS","progress":42,"native":{{Native}}}"""),
            Queue + "/requests/video-1/status" => FixtureHost.Json("""{"status":"COMPLETED"}"""),
            Queue + "/requests/video-1" => FixtureHost.Json($$"""{"status":"COMPLETED","data":[{"url":"https://assets.example/clip.webm?sig=temporary","native":{{Native}}}]}"""),
            "/clip.webm?sig=temporary" => Binary("video/webm"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var pending = await poll.GetAsync(Videos + "/" + operation, Key(Max));
        var progress = await Body(pending);
        Assert.Equal("pending", (string?)progress["status"]);
        Assert.Equal(42, (int?)progress["providerMetadata"]![Max]!["progress"]);
        using var completed = await poll.GetAsync(Videos + "/" + operation, Key(Max));
        var result = await Body(completed);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal(Native, result["providerMetadata"]![Max]!["data"]![0]!["native"]!.ToJsonString());
        Assert.DoesNotContain("sig=", result.ToJsonString());
        Assert.All(poll.Requests.Where(row => row.Host == "api.modelmax.io"), row => AssertAuth(row, Max));
        Assert.Empty(Assert.Single(poll.Requests, row => row.Host == "assets.example").Headers);
    }

    [Fact]
    public async Task ModelMax_failed_queue_does_not_fetch_results_or_assets()
    {
        await using var host = await Start(request => request.Path switch
        {
            Queue => FixtureHost.Json("""{"request_id":"failed-id"}"""),
            Queue + "/requests/failed-id/status" => FixtureHost.Json($$"""{"status":"FAILED","error":"Render rejected","diagnostic":{{Native}}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var started = await host.PostAsync(Videos, """{"model":"modelmax/google/veo-3","prompt":"test"}""", Key(Max));
        var path = Videos + "/" + (string?)(await Body(started))["operation"];
        using var failed = await host.GetAsync(path, Key(Max));
        var result = await Body(failed);
        Assert.Equal("error", (string?)result["status"]);
        Assert.Equal("Render rejected", (string?)result["error"]);
        Assert.Equal(Native, result["providerMetadata"]![Max]!["diagnostic"]!.ToJsonString());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task ModelMax_cancels_the_upstream_status_request_when_the_client_disconnects()
    {
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request => request.Path == Queue ? FixtureHost.Json("""{"request_id":"cancel-id"}""")
            : throw new InvalidOperationException(request.Path),
            services => services.AddHttpClient(Max).AddHttpMessageHandler(() => new BlockingStatus(polling, cancelled)));
        using var started = await host.PostAsync(Videos, """{"model":"modelmax/google/veo-3","prompt":"test"}""", Key(Max));
        using var request = new HttpRequestMessage(HttpMethod.Get, Videos + "/" + (string?)(await Body(started))["operation"]);
        request.Headers.Add(Key(Max).Item1, Key(Max).Item2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sending = host.Client.SendAsync(request, timeout.Token);
        await polling.Task.WaitAsync(timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sending);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(host.Requests);
    }

    private sealed class BlockingStatus(TaskCompletionSource polling, TaskCompletionSource cancelled) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)) return await base.SendAsync(request, ct);
            polling.TrySetResult();
            using var registration = ct.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Status fixture unexpectedly continued.");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, Action<IServiceCollection>? configure = null)
        => FixtureHost.StartAsync(upstream, services =>
        {
            services.AddMemoryRouter().AddRaxAI().AddModelMax().AddStreaikReferences();
            configure?.Invoke(services);
        },
            additionalHttpClients: [Memory, Rax, Max, "modelmax-assets"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    private static void AssertAuth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal("Bearer " + Key(provider).Item2, request.Headers["Authorization"]);
        Assert.DoesNotContain(request.Headers.Keys, key => key.StartsWith("X-", StringComparison.OrdinalIgnoreCase) && key.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
