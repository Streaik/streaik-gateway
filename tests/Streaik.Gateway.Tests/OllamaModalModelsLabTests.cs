using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class OllamaModalModelsLabTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string ImageModels = "/api/v4/dreambooth/model_list";
    private const string LabChat = "/api/v7/llm/chat/completions";
    private const string LabMessages = "/api/v7/llm/v1/messages";
    private const string LabModels = "/api/v7/llm/v1/models";
    private const string LabImage = "/api/v6/images/text2img";
    private const string Ollama = "ollama";
    private const string Modal = "modal";
    private const string Lab = "modelslab";
    private static readonly (string, string) Endpoint = ("X-Modal-Endpoint", "caller-one");

    [Theory]
    [InlineData(Ollama, Chat, Chat, false)]
    [InlineData(Ollama, Chat, Chat, true)]
    [InlineData(Ollama, Responses, Responses, false)]
    [InlineData(Ollama, Responses, Responses, true)]
    [InlineData(Ollama, Messages, Messages, false)]
    [InlineData(Ollama, Messages, Messages, true)]
    [InlineData(Ollama, Vercel, Responses, true)]
    [InlineData(Modal, Chat, Chat, false)]
    [InlineData(Modal, Responses, Chat, true)]
    [InlineData(Modal, Messages, Chat, false)]
    [InlineData(Modal, Vercel, Chat, true)]
    [InlineData(Lab, Chat, LabChat, false)]
    [InlineData(Lab, Messages, LabMessages, true)]
    [InlineData(Lab, Responses, LabChat, false)]
    [InlineData(Lab, Vercel, LabChat, true)]
    public async Task Language_uses_the_expected_protocol_and_native_options(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start();
        var body = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var extra = JsonNode.Parse("""{"future_option":{"depth":2,"flags":[null,false]}}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = extra };
        else body[provider] = extra;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), Endpoint, ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route != Vercel || provider != Ollama)
            Assert.Contains(stream && upstream is Messages or LabMessages ? "future_content" : "future_response", wire);
        var request = Assert.Single(host.Requests, r => r.Path != ImageModels);
        Assert.Equal(upstream, request.Path);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.Equal(2, (int?)request.Body["future_option"]?["depth"]);
        Assert.False((bool?)request.Body["future_option"]?["flags"]?[1]);
        Assert.Null(request.Body[provider]);
        Assert.Equal($"Bearer {provider}-fixture-key", request.Headers["Authorization"]);
        Assert.DoesNotContain("X-Modal-Endpoint", request.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        if (upstream is Messages or LabMessages) Assert.Equal("fixture-beta", request.Headers["anthropic-beta"]);
    }

    [Fact]
    public async Task Discovery_merges_models_and_only_sends_credentials_to_the_selected_provider()
    {
        await using var host = await Start();
        using var response = await host.GetAsync("/v1/models", Endpoint, Key(Modal), Key(Lab));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "ollama/vendor/Model");
        Assert.Contains(models, m => (string?)m?["id"] == "modal/vendor/Model");
        Assert.Contains(models, m => (string?)m?["id"] == "modelslab/vendor/Model");
        Assert.Contains(models, m => (string?)m?["id"] == "modelslab/community-image" && (string?)m["type"] == "image");
        Assert.Contains(models, m => (string?)m?["id"] == "modelslab/music_gen" && (string?)m["type"] == "speech");
        Assert.Contains(models, m => (string?)m?["id"] == "modelslab/wan2.2" && (string?)m["type"] == "video");
        Assert.False(Assert.Single(host.Requests, r => r.Host == "ollama.com").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer modal-fixture-key", Assert.Single(host.Requests, r => r.Host == "api.caller-one.modal.direct").Headers["Authorization"]);
        Assert.Equal("Bearer modelslab-fixture-key", Assert.Single(host.Requests, r => r.Path == LabModels).Headers["Authorization"]);
    }

    [Fact]
    public async Task Modal_validates_endpoint_before_sending_and_isolates_parallel_and_managed_settings()
    {
        var body = GatewayTests.Request(Chat, "modal/vendor/Model", false).ToJsonString();
        await using var host = await Start();
        using var missing = await host.PostAsync(Chat, body, Key(Modal));
        using var invalid = await host.PostAsync(Chat, body, Key(Modal), (Endpoint.Item1, "example.test"));
        using var duplicate = await host.PostAsync(Chat, body, Key(Modal), Endpoint, (Endpoint.Item1, "caller-two"));
        Assert.All(new[] { missing, invalid, duplicate }, result => Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode));
        Assert.Empty(host.Requests);
        var sent = await Task.WhenAll(host.PostAsync(Chat, body, Key(Modal), Endpoint),
            host.PostAsync(Chat, body, ("X-Modal-Key", "second"), (Endpoint.Item1, "caller-two")));
        foreach (var result in sent) { using (result) result.EnsureSuccessStatusCode(); }
        Assert.Equal("Bearer modal-fixture-key", Assert.Single(host.Requests, r => r.Host == "api.caller-one.modal.direct").Headers["Authorization"]);
        Assert.Equal("Bearer second", Assert.Single(host.Requests, r => r.Host == "api.caller-two.modal.direct").Headers["Authorization"]);

        await using var managed = await Start(headerAuth: false);
        using var response = await managed.PostAsync(Chat, body, Key(Modal), Endpoint);
        await GatewayTests.Success(response);
        var upstream = Assert.Single(managed.Requests);
        Assert.Equal("api.host-config.modal.direct", upstream.Host);
        Assert.Equal("Bearer managed-key", upstream.Headers["Authorization"]);
    }

    [Fact]
    public async Task Ollama_compatibility_chat_replays_native_tool_items()
    {
        const string item = """{"id":"fc_fixture","type":"function_call","call_id":"call_fixture","name":"lookup","arguments":"{}","status":"completed","opaque_state":{"value":7}}""";
        await using var host = await Start(request => request.Path == Responses ? FixtureHost.Sse(
            $$"""{"type":"response.output_item.done","sequence_number":1,"output_index":0,"item":{{item}}}""",
            $$$"""{"type":"response.completed","sequence_number":2,"response":{"id":"resp_fixture","object":"response","created_at":1,"model":"vendor/Model","status":"completed","output":[{{{item}}}]}}""") : Reply(request));
        var body = GatewayTests.Request(Vercel, "ollama/vendor/Model", true);
        using var first = await host.PostAsync(Vercel, body.ToJsonString(), Key(Ollama));
        var wire = await GatewayTests.Success(first);
        var tool = GatewayTests.Part(wire, "tool-input-available");
        Assert.Contains("opaque_state", tool["providerMetadata"]!.ToJsonString());
        body["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = "call_fixture",
                ["state"] = "output-available", ["input"] = new JsonObject(), ["output"] = "found", ["callProviderMetadata"] = tool["providerMetadata"]!.DeepClone(),
                ["approval"] = new JsonObject { ["id"] = "call_fixture", ["approved"] = true } }) });
        using var second = await host.PostAsync(Vercel, body.ToJsonString(), Key(Ollama));
        await GatewayTests.Success(second);
        var input = host.Requests.Last().Body!["input"]!.AsArray();
        Assert.Equal(7, (int?)Assert.Single(input, node => (string?)node?["type"] == "function_call")?["opaque_state"]?["value"]);
        Assert.Contains(input, node => (string?)node?["type"] == "function_call_output" && (string?)node?["call_id"] == "call_fixture");
    }

    [Fact]
    public async Task Image_chat_polls_same_origin_and_downloads_inline_without_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            LabImage => Queued(),
            "/api/v6/images/fetch/43" => FixtureHost.Json("""{"status":"success","id":43,"output":["https://assets.example.com/image.png?signature=private"],"meta":{"nested":[null,7]}}"""),
            "/image.png?signature=private" => Asset(request, "image/png"),
            _ => Reply(request)
        });
        var input = GatewayTests.Request(Vercel, "modelslab/community-image", true);
        input["providerMetadata"] = JsonNode.Parse("""{"modelslab":{"seed":19,"key":"ignore","model_id":"wrong","prompt":"wrong","extension":{"active":true}}}""");
        using var response = await host.PostAsync(Vercel, input.ToJsonString(), Key(Lab));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image/png", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("nested", wire);
        Assert.DoesNotContain("signature=private", wire);
        var submit = Assert.Single(host.Requests, r => r.Path == LabImage);
        Assert.Equal("community-image", (string?)submit.Body!["model_id"]);
        Assert.Equal(19, (int?)submit.Body["seed"]);
        Assert.True((bool?)submit.Body["extension"]?["active"]);
        Assert.Equal("modelslab-fixture-key", (string?)submit.Body["key"]);
        Assert.DoesNotContain(host.Requests, r => r.Host == "not-the-api.example.com");
    }

    [Fact]
    public async Task Image_polling_stops_when_the_request_is_canceled()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Assert.Equal(LabImage, request.Path);
            var result = Queued();
            result.Headers.RetryAfter = new(TimeSpan.FromSeconds(15));
            submitted.TrySetResult();
            return result;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations")
        {
            Content = new StringContent("""{"model":"modelslab/flux","prompt":"paint"}""", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Key(Lab).Item1, Key(Lab).Item2);
        var pending = host.Client.SendAsync(request, timeout.Token);
        await submitted.Task.WaitAsync(timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("music_gen")]
    [InlineData("sfx")]
    public async Task Audio_uses_the_native_operation_and_retains_metadata(string model)
    {
        await using var host = await Start(request => request.Path == $"/api/v6/voice/{model}"
            ? FixtureHost.Json("""{"status":"success","output":["data:audio/wav;base64,AQID"],"meta":{"job":"audio-trace"}}""") : Reply(request));
        using var response = await host.PostAsync("/api/speech", $$$$"""
            {"model":"modelslab/{{{{model}}}}","text":"gentle rain","providerOptions":{"modelslab":{"duration":5}}}
            """, Key(Lab));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("audio-trace", wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal($"/api/v6/voice/{model}", request.Path);
        Assert.Equal("gentle rain", (string?)request.Body!["prompt"]);
        Assert.Equal(5, (int?)request.Body["duration"]);
        Assert.DoesNotContain("modelslab-fixture-key", wire);
    }

    [Fact]
    public async Task Video_operation_can_be_polled_without_resubmitting_and_returns_inline_media()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/api/v6/video/text2video_ultra" => Queued(),
            "/api/v6/video/fetch/43" => ++polls == 1 ? Queued() : FixtureHost.Json("""{"status":"success","id":"43","output":["data:video/mp4;base64,AQID"],"meta":{"future":3}}"""),
            _ => Reply(request)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"modelslab/wan2.2","prompt":"A sailboat","providerOptions":{"modelslab":{"negative_prompt":"rain"}}}""", Key(Lab));
        var job = await Body(start);
        Assert.Equal(43, (int?)job["providerMetadata"]?[Lab]?["id"]);
        var path = "/api/videos/" + (string)job["operation"]!;
        using var pending = await host.GetAsync(path, Key(Lab));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync(path, Key(Lab));
        var final = await Body(completed);
        Assert.Equal("AQID", (string?)final["videos"]?[0]?["data"]);
        Assert.Equal(3, (int?)final["providerMetadata"]?[Lab]?["meta"]?["future"]);
        Assert.Equal("rain", (string?)Assert.Single(host.Requests, r => r.Path == "/api/v6/video/text2video_ultra").Body!["negative_prompt"]);
        Assert.Equal(2, polls);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null, bool headerAuth = true)
        => FixtureHost.StartAsync(reply ?? Reply,
            configure: services => services.AddOllama().AddModal().AddModelsLab().AddStreaikReferences(),
            configureHost: builder =>
            {
                builder.Configuration["Providers:modal:Endpoint"] = "host-config";
                builder.Configuration["Providers:modal:ApiKey"] = "managed-key";
                builder.Configuration["Providers:ollama:AllowKeylessModelListing"] = "true";
            },
            additionalHttpClients: [Ollama, Modal, Lab, "modelslab-assets"], fixtureProviderSettings: false, headerAuth: headerAuth);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        ImageModels => FixtureHost.Json("""[{"model_id":"community-image","model_name":"Community Image","status":"model_ready"}]"""),
        LabChat => FixtureHost.Reply(request with { Path = Chat }),
        LabMessages => FixtureHost.Reply(request with { Path = Messages }),
        LabModels => FixtureHost.Reply(request with { Path = "/v1/models" }),
        _ => FixtureHost.Reply(request)
    };

    private static HttpResponseMessage Queued()
    {
        var response = FixtureHost.Json("""{"status":"processing","id":43,"fetch_result":"https://not-the-api.example.com/fetch/43"}""");
        response.Headers.RetryAfter = new(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.Equal("assets.example.com", request.Host);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal("GET", request.Method);
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture-key");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
