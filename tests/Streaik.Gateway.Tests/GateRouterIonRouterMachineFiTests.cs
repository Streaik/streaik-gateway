using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.GateRouter;
using Streaik.Providers.IonRouter;
using Streaik.Providers.MachineFi;

namespace Streaik.Gateway.Tests;

public sealed class GateRouterIonRouterMachineFiTests
{
    private const string Chat = "/v1/chat/completions", WebChat = "/api/chat", Messages = "/v1/messages", Responses = "/v1/responses";
    private const string Image = "/v1/images/generations", Speech = "/v1/audio/speech", Spark = "/api/spark/v1/decisions";
    private const string Future = "{\"values\":[null,false,0,{\"empty\":[]}]}";
    private const string IonModels = """
        {"data":[{"id":"vendor/Chat","type":"chat"},{"id":"vendor/Draw","modality":"text_to_image"},
        {"id":"vendor/Voice","type":"text-to-speech"},{"id":"nari/dia-1.6b"},{"id":"vendor/Old","active":false}]}
        """;
    private const string SdkDecision = """
        {"model":"machinefi/trio-spark-v1.3","state":[{"type":"json","value":{"pixels":[null,0],"visible":false}}],
         "questions":{"next":{"type":"choice","instructions":"Pick a direction","criteria":{"left":{"hint":1},"right":"East"}}}}
        """;
    private static readonly (string, string) Gate = ("X-GateRouter-Key", "gate-fixture"),
        Ion = ("X-IonRouter-Key", "ion-fixture"), Machine = ("X-MachineFi-Key", "machine-fixture");

    [Fact]
    public async Task Discovery_keeps_native_ids_and_does_not_send_GateRouter_credentials_to_public_listing()
    {
        await using var host = await Start(Reply);
        using var anonymous = await host.GetAsync("/v1/models");
        var catalog = await GatewayTests.Success(anonymous);
        Assert.Contains("gaterouter/vendor/Chat", catalog);
        Assert.DoesNotContain("ionrouter/", catalog);
        Assert.DoesNotContain("machinefi/", catalog);
        using var response = await host.GetAsync("/v1/models", Gate, Ion, Machine);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("publisher", (string?)models["gaterouter/vendor/Chat"]!["owned_by"]);
        Assert.Equal("language", (string?)models["ionrouter/vendor/Chat"]!["type"]);
        Assert.Equal("image", (string?)models["ionrouter/vendor/Draw"]!["type"]);
        Assert.Equal("speech", (string?)models["ionrouter/vendor/Voice"]!["type"]);
        Assert.Equal("speech", (string?)models["ionrouter/nari/dia-1.6b"]!["type"]);
        Assert.False(models.ContainsKey("ionrouter/vendor/Old"));
        Assert.Equal("decision", (string?)models["machinefi/trio-spark-v1.3"]!["type"]);
        Assert.All(host.Requests.Where(request => request.Host == "api.gaterouter.ai"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal("Bearer ion-fixture", Assert.Single(host.Requests, request => request.Host == "api.ionrouter.io").Headers["Authorization"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "platform.machinefi.com");
    }

    [Theory]
    [InlineData("gaterouter", Chat, false)]
    [InlineData("gaterouter", Chat, true)]
    [InlineData("gaterouter", Responses, true)]
    [InlineData("gaterouter", Messages, false)]
    [InlineData("gaterouter", WebChat, true)]
    [InlineData("ionrouter", Chat, true)]
    [InlineData("ionrouter", Responses, false)]
    [InlineData("ionrouter", Messages, true)]
    [InlineData("ionrouter", WebChat, true)]
    public async Task Chat_bridges_preserve_extensions_and_protect_routing(string provider, string route, bool stream)
    {
        await using var host = await Start(Reply);
        var turn = GatewayTests.Request(route, provider + "/vendor/Chat", stream);
        var options = new JsonObject { ["native_option"] = JsonNode.Parse(Future), ["model"] = "forged", ["stream"] = !stream, ["authorization"] = "forged" };
        if (route == WebChat) turn["providerMetadata"] = new JsonObject { [provider] = options };
        else if (route == Messages || route == Responses) turn["providerOptions"] = new JsonObject { [provider] = options };
        else turn[provider] = options;
        using var response = await host.PostAsync(route, turn.ToJsonString(), Gate, Ion, Machine);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("native reply", wire);
        Assert.Contains("native_trace", wire);
        Assert.Contains("native_metadata", wire);
        if (stream) Assert.Contains(route switch { Messages => "message_stop", Responses => "response.completed", WebChat => "finish", _ => "[DONE]" }, wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(provider == "gaterouter" ? ("api.gaterouter.ai", "/openai" + Chat, "Bearer gate-fixture")
            : ("api.ionrouter.io", Chat, "Bearer ion-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal("vendor/Chat", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["native_option"]));
        Assert.False(sent.Body.AsObject().ContainsKey("authorization"));
        Assert.False(sent.Body.AsObject().ContainsKey(provider));
    }

    [Fact]
    public async Task GateRouter_replays_client_tool_results_without_reconstructing_history()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"gaterouter/vendor/Chat","input":[{"role":"user","content":"lookup"},
              {"type":"function_call","call_id":"call_1","name":"lookup","arguments":"{\"id\":1}"},
              {"type":"function_call_output","call_id":"call_1","output":"found"}]}
            """, Gate);
        await GatewayTests.Success(response);
        var messages = Assert.Single(host.Requests).Body!["messages"]!;
        Assert.Equal("call_1", (string?)messages[1]!["tool_calls"]![0]!["id"]);
        Assert.Equal("call_1", (string?)messages[2]!["tool_call_id"]);
        Assert.Equal("found", (string?)messages[2]!["content"]);
    }

    [Fact]
    public async Task IonRouter_preserves_image_settings_and_downloads_inline_media_without_auth()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/images", """
            {"model":"ionrouter/vendor/Draw","prompt":"draw","n":2,"seed":0,"aspectRatio":"16:9",
             "providerOptions":{"ionrouter":{"model":"forged","prompt":"forged","width":100,"future":{"values":[null,false]}}}}
            """, Ion);
        var output = await Body(sdk);
        Assert.Equal("data:image/webp;base64,AQID", (string?)output["images"]![0]);
        Assert.Equal("image-trace", (string?)output["providerMetadata"]!["ionrouter"]!["data"]![0]!["native_id"]);
        Assert.Contains("unsupported", output["warnings"]!.ToJsonString());
        var upstream = Assert.Single(host.Requests, request => request.Path == Image);
        Assert.Equal("vendor/Draw", (string?)upstream.Body!["model"]);
        Assert.Equal(1920, (int?)upstream.Body["width"]);
        Assert.Equal(1080, (int?)upstream.Body["height"]);
        Assert.Equal(0, (int?)upstream.Body["seed"]);
        Assert.Equal("draw", (string?)upstream.Body["prompt"]);
        Assert.False((bool?)upstream.Body["future"]!["values"]![1]);
        Assert.False(upstream.Body.AsObject().ContainsKey("n"));
        Assert.False(Assert.Single(host.Requests, request => request.Host == "media.example.com").Headers.ContainsKey("Authorization"));

        using var stream = await host.PostAsync(Image, """
            {"model":"ionrouter/vendor/Draw","prompt":"draw","size":"640x480","stream":true,"partial_images":1}
            """, Ion);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", events);
        Assert.Contains("image-trace", events);
        var batch = host.Requests.Last(request => request.Path == Image);
        Assert.Equal(640, (int?)batch.Body!["width"]);
        Assert.False(batch.Stream);

        using var nativeUrl = await host.PostAsync(Image, """
            {"model":"ionrouter/vendor/Draw","prompt":"draw","response_format":"url"}
            """, Ion);
        Assert.Equal("https://media.example.com/ion.webp", (string?)(await Body(nativeUrl))["data"]![0]!["url"]);
        Assert.Equal(2, host.Requests.Count(request => request.Host == "media.example.com"));
    }

    [Theory]
    [InlineData(WebChat, "vendor/Draw", "generate_image")]
    [InlineData(Responses, "vendor/Draw", "image_generation_call")]
    [InlineData(WebChat, "vendor/Voice", "synthesize_speech")]
    [InlineData(Messages, "vendor/Voice", "audio/wav")]
    [InlineData(Chat, "nari/dia-1.6b", "audio/wav")]
    public async Task IonRouter_routes_cataloged_media_to_the_native_media_endpoint(string route, string model, string marker)
    {
        await using var host = await Start(Reply);
        var turn = GatewayTests.Request(route, "ionrouter/" + model, false);
        using var response = await host.PostAsync(route, turn.ToJsonString(), Ion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(marker, wire);
        Assert.Contains("AQID", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(model == "vendor/Draw" ? Image : Speech, sent.Path);
        Assert.Equal(model, (string?)sent.Body!["model"]);
    }

    [Fact]
    public async Task IonRouter_keeps_speech_options_and_uses_existing_audio_framing()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"ionrouter/vendor/Voice","text":"read","voice":"speaker","speed":1.25,"outputFormat":"wav","instructions":"slowly","language":"en",
             "providerOptions":{"ionrouter":{"input":"forged","future":[null,0,false]}}}
            """, Ion);
        var output = await Body(sdk);
        Assert.Equal("AQID", (string?)output["audio"]!["base64"]);
        Assert.Equal("audio/wav", (string?)output["audio"]!["mediaType"]);
        Assert.Contains("speech-trace", output["providerMetadata"]!.ToJsonString());
        Assert.Contains("instructions", output["warnings"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("read", (string?)sent.Body!["input"]);
        Assert.Equal("speaker", (string?)sent.Body["voice"]);
        Assert.Equal(1.25, (double?)sent.Body["speed"]);
        Assert.Equal("wav", (string?)sent.Body["response_format"]);
        Assert.False((bool?)sent.Body["future"]![2]);
        Assert.False(sent.Body.AsObject().ContainsKey("instructions"));

        using var binary = await host.PostAsync(Speech, """{"model":"ionrouter/vendor/Voice","input":"read"}""", Ion);
        Assert.Equal("audio/wav", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var stream = await host.PostAsync(Speech, """
            {"model":"ionrouter/vendor/Voice","input":"read","stream_format":"sse","ionrouter":{"future":[null,false]}}
            """, Ion);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.Contains("speech-trace", wire);
        Assert.False(host.Requests.Last().Body!.AsObject().ContainsKey("stream_format"));
        Assert.False((bool?)host.Requests.Last().Body!["future"]![1]);
    }

    [Fact]
    public async Task MachineFi_preserves_raw_state_probabilities_usage_and_idempotency_on_both_routes()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/decisions", SdkDecision, Machine, ("Idempotency-Key", "stable-client-key"));
        var sdkResult = await Body(sdk);
        Assert.Equal("right", (string?)sdkResult["answers"]!["next"]!["choice"]);
        Assert.Equal(0.75, (double?)sdkResult["answers"]!["next"]!["probabilities"]!["right"]);
        Assert.Equal(12, (int?)sdkResult["usage"]!["inputTokens"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sdkResult["providerMetadata"]!["machinefi"]!["future"]));
        Assert.Equal("decision-trace", (string?)sdkResult["response"]!["id"]);
        var sdkCall = Assert.Single(host.Requests);
        Assert.Equal("stable-client-key", sdkCall.Headers["Idempotency-Key"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(SdkDecision)!["state"]![0]!["value"], sdkCall.Body!["state"]));
        Assert.Equal("{\"hint\":1}", (string?)sdkCall.Body["choices"]![0]!["description"]);

        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"machinefi/trio-spark-v1.3","input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "questions":[{"type":"choice","name":"next","instructions":"Pick a direction","choices":[{"value":"left"},{"value":"right"}]}]}
            """, Machine, Gate);
        var result = await Body(native);
        Assert.Equal("right", (string?)result["answers"]![0]!["choice"]);
        Assert.Equal(0.75, (double?)result["answers"]![0]!["confidence"]);
        Assert.Equal(14, (int?)result["usage"]!["total_tokens"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), result["providerMetadata"]!["machinefi"]!["future"]));
        Assert.True(Guid.TryParse(host.Requests.Last().Headers["Idempotency-Key"], out _));
        Assert.Equal("data:image/png;base64,AQID", (string?)host.Requests.Last().Body!["state"]![0]!["content"]![0]!["image_url"]);
        Assert.All(host.Requests, sent => Assert.Equal(("platform.machinefi.com", Spark, "Bearer machine-fixture"),
            (sent.Host, sent.Path, sent.Headers["Authorization"])));
    }

    [Fact]
    public async Task Unsupported_capabilities_and_invalid_Decisions_do_not_call_upstream()
    {
        await using var host = await Start(Reply);
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"ionrouter/vendor/Draw","prompt":"edit","images":[{"image_url":"https://media.example.com/reference.webp"}]}
            """, Ion);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        using var missingKey = await host.PostAsync(Chat, GatewayTests.Request(Chat, "gaterouter/vendor/Chat", false).ToJsonString(), Ion);
        Assert.False(missingKey.IsSuccessStatusCode);
        using var wrongMode = await host.PostAsync(WebChat, GatewayTests.Request(WebChat, "machinefi/trio-spark-v1.3", true).ToJsonString(), Machine);
        Assert.False(wrongMode.IsSuccessStatusCode);
        var bad = JsonNode.Parse(SdkDecision)!;
        bad["questions"]!["next"]!["criteria"]!.AsObject().Remove("right");
        using var invalid = await host.PostAsync("/api/decisions", bad.ToJsonString(), Machine);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Invalid_MachineFi_distribution_is_an_upstream_error()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"choice_id":"right","probabilities":{"left":0.4,"right":0.8},"usage":{}}
            """));
        using var response = await host.PostAsync("/api/decisions", SdkDecision, Machine);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddGateRouter().AddIonRouter().AddMachineFi(),
            configureHost: builder => builder.Configuration["Providers:gaterouter:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["gaterouter", "ionrouter", "ionrouter-assets", "machinefi"]);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.gaterouter.ai", "/openai/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","owned_by":"publisher"}]}"""),
        ("api.ionrouter.io", "/v1/models") => FixtureHost.Json(IonModels),
        ("api.gaterouter.ai", "/openai/v1/chat/completions") or ("api.ionrouter.io", Chat) => request.Stream
            ? FixtureHost.Sse("""
                {"id":"test","object":"chat.completion.chunk","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{"role":"assistant","content":"native reply"},"finish_reason":null}],"native_trace":{"values":[null,4]},"metadata":{"native_metadata":[false,0,null]}}
                """, """
                {"id":"test","object":"chat.completion.chunk","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}
                """, "[DONE]")
            : FixtureHost.Json("""
                {"id":"test","object":"chat.completion","created":1,"model":"vendor/Chat","choices":[{"index":0,"message":{"role":"assistant","content":"native reply"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3},"native_trace":{"values":[null,4]},"metadata":{"native_metadata":[false,0,null]}}
                """),
        ("api.ionrouter.io", Image) => FixtureHost.Json("""{"data":[{"url":"https://media.example.com/ion.webp","native_id":"image-trace"}]}"""),
        ("media.example.com", "/ion.webp") => Bytes("image/webp"),
        ("api.ionrouter.io", Speech) => Bytes("audio/wav", "speech-trace"),
        ("platform.machinefi.com", Spark) => DecisionReply(),
        _ => throw new InvalidOperationException($"Unexpected upstream request: {request.Method} {request.Host}{request.Path}")
    };

    private static HttpResponseMessage DecisionReply()
    {
        var response = FixtureHost.Json("""
            {"choice":{"id":"right"},"probabilities":[{"choice_id":"left","probability":0.25},{"id":"right","probability":0.75}],
             "usage":{"inputTokens":12,"output_tokens":2},"future":{"values":[null,false,0,{"empty":[]}]}}
            """);
        response.Headers.Add("x-request-id", "decision-trace");
        return response;
    }

    private static HttpResponseMessage Bytes(string media, string? id = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(media);
        if (id is not null) response.Headers.Add("x-request-id", id);
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
