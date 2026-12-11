using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.GMICloud;
using Streaik.Providers.Gnani;
using Streaik.Providers.MaritacaAI;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class MaritacaGnaniGMICloudTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Serving = "api.gmi-serving.com", ConsoleHost = "console.gmicloud.ai";
    private const string Queue = "/api/v1/ie/requestqueue/apikey/requests", Router = "/api/v1/ie/recommendation/autoroute";
    private const string Opaque = "{\"values\":[1,null,{\"a\":false}]}";
    private static readonly (string, string) Maritaca = ("x-maritacaai-key", "fixture-maritaca");
    private static readonly (string, string) Gnani = ("x-gnani-key", "fixture-gnani");
    private static readonly (string, string) Gmi = ("x-gmicloud-key", "fixture-gmi");

    [Fact]
    public async Task Catalog_combines_native_and_static_models_with_keys_scoped_to_their_hosts()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("chat.maritaca.ai", "/api/v1/models") => FixtureHost.Json("""[{"id":"sabia-fixture","context_length":32000}]"""),
            (Serving, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"some/text","pricing":{"input":"1.25","output":2}}]}"""),
            (ConsoleHost, "/api/v1/ie/requestqueue/apikey/models") => FixtureHost.Json("""["some/video","some/video"]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Maritaca, Gnani, Gmi);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!, item => item!);
        Assert.Equal(32000, (int?)models["maritacaai/sabia-fixture"]["context_window"]);
        Assert.Equal("speech", (string?)models["gnani/vachana-vc-v1"]["type"]);
        Assert.Equal("transcription", (string?)models["gnani/prisma-v3.0"]["type"]);
        Assert.Equal("video", (string?)models["gmicloud/some/video"]["type"]);
        Assert.Equal("language", (string?)models["gmicloud/some/text"]["type"]);
        Assert.Equal(1.25m, (decimal?)models["gmicloud/some/text"]["pricing"]!["input"]);
        foreach (var mode in new[] { "cost", "balanced", "quality" }) Assert.Contains($"gmicloud/autoroute-{mode}", models.Keys);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + (request.Host == "chat.maritaca.ai" ? Maritaca.Item2 : Gmi.Item2), request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Maritaca_preserves_extensions_on_native_chat_completions()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/chat/completions", request.Path);
            Assert.Equal("Bearer " + Maritaca.Item2, request.Headers["Authorization"]);
            Assert.Equal("sabia-fixture", (string?)request.Body!["model"]);
            Assert.Equal(Opaque, request.Body["future"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            return FixtureHost.Json($$"""{"id":"chat-1","created":1,"model":"sabia-fixture","choices":[{"index":0,"message":{"role":"assistant","content":"Olá"},"finish_reason":"stop"}],"future":{{Opaque}}}""");
        });
        var body = GatewayTests.Request(Chat, "maritacaai/sabia-fixture", false);
        body["maritacaai"] = JsonNode.Parse($$"""{"future":{{Opaque}},"model":"wrong","api_key":"spoof"}""");
        using var response = await host.PostAsync(Chat, body.ToJsonString(), Maritaca);
        Assert.Equal(Opaque, JsonNode.Parse(await GatewayTests.Success(response))!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task Maritaca_chat_supports_integrated_tools_and_preserves_inline_files()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("chat.maritaca.ai", "/api/v1/responses"), (request.Host, request.Path));
            Assert.False((bool?)request.Body!["stream"]);
            Assert.False((bool?)request.Body["store"]);
            Assert.Equal(Opaque, request.Body["future"]!.ToJsonString());
            var tools = request.Body["tools"]!.AsArray().ToDictionary(t => (string)t!["type"]!);
            Assert.Contains("code_interpreter", tools.Keys);
            Assert.Contains("web_search", tools.Keys);
            Assert.Equal(Opaque, tools["data_ocean"]!["config"]!.ToJsonString());
            return FixtureHost.Json("""{"id":"r1","model":"sabia-fixture","created_at":1,"status":"completed","output":[{"id":"m1","type":"message","role":"assistant","content":[{"type":"output_text","text":"Relatório"}]}],"generated_files":[{"filename":"report.csv","mime_type":"text/csv","content_base64":"AQID"}]}""");
        });
        var body = GatewayTests.Request(Web, "maritacaai/sabia-fixture", true);
        body["providerMetadata"] = JsonNode.Parse($$$"""{"maritacaai":{"future":{{{Opaque}}},"tools":[{"type":"code_execution"},{"type":"web_search"},{"type":"data_ocean","config":{{{Opaque}}}}]}}""");
        using var response = await host.PostAsync(Web, body.ToJsonString(), Maritaca);
        var output = await GatewayTests.Success(response);
        Assert.Contains("data:text/csv;base64,AQID", output);
        Assert.Contains("report.csv", output);
        Assert.Contains("nativeItem", output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Maritaca_uses_native_Responses_streaming(string route)
    {
        const string result = """{"id":"r1","model":"sabia-fixture","created_at":1,"status":"completed","output":[{"id":"m1","type":"message","role":"assistant","content":[{"type":"output_text","text":"native response"}]}]}""";
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/responses", request.Path);
            Assert.True((bool?)request.Body!["stream"]);
            return FixtureHost.Sse("""{"type":"response.output_text.delta","output_index":0,"content_index":0,"item_id":"m1","sequence_number":1,"delta":"native response"}""",
                $$"""{"type":"response.completed","sequence_number":2,"response":{{result}}}""");
        });
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "maritacaai/sabia-fixture", true).ToJsonString(), Maritaca);
        Assert.Contains("native response", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Maritaca_replays_native_assistant_content_without_retaining_a_server_session()
    {
        var turn = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/responses", request.Path);
            Assert.Null(request.Body!["previous_response_id"]);
            Assert.False((bool?)request.Body["store"]);
            if (++turn == 2)
            {
                var replay = Assert.Single(request.Body["input"]!.AsArray(), item => (string?)item?["role"] == "assistant")!;
                Assert.Equal("first", (string?)replay["id"]);
                Assert.Equal(Opaque, replay["content"]![0]!["future"]!.ToJsonString());
            }
            return FixtureHost.Sse($$$"""{"type":"response.completed","sequence_number":1,"response":{"id":"r1","model":"sabia","created_at":1,"status":"completed","output":[{"type":"message","role":"assistant","id":"first","content":[{"type":"output_text","text":"replay me","future":{{{Opaque}}}}]}]}}""");
        });
        var body = GatewayTests.Request(Web, "maritacaai/sabia", true);
        using var first = await host.PostAsync(Web, body.ToJsonString(), Maritaca);
        var wire = await GatewayTests.Success(first);
        var textEnd = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])).Single(part => (string?)part?["type"] == "text-end")!;
        var history = body["messages"]!.AsArray();
        var nextUser = history[0]!.DeepClone();
        nextUser["id"] = "next";
        history.Add(new JsonObject { ["id"] = "assistant-1", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            { ["type"] = "text", ["text"] = "replay me", ["providerMetadata"] = textEnd["providerMetadata"]!.DeepClone() }) });
        history.Add(nextUser);
        using var second = await host.PostAsync(Web, body.ToJsonString(), Maritaca);
        Assert.Contains("replay me", await GatewayTests.Success(second));
        Assert.Equal(2, turn);
    }

    [Fact]
    public async Task Gnani_transcription_preserves_native_fields_and_cannot_override_audio_or_credentials()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.vachana.ai", "/stt/v3"), (request.Host, request.Path));
            Assert.Equal(Gnani.Item2, request.Headers["X-API-Key-ID"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Contains("audio_file", request.RawBody);
            Assert.Contains("language_code", request.RawBody);
            Assert.Contains("hi-IN", request.RawBody);
            Assert.Contains(Opaque, request.RawBody);
            Assert.DoesNotContain("spoof", request.RawBody);
            return FixtureHost.Json($$"""{"success":true,"transcript":"hello","detected_language_code":"hi-IN","future":{{Opaque}},"api_key":"fixture-gnani"}""");
        });
        using var response = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"gnani/gnani-prisma-v2.5","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"gnani":{"language_code":"hi-IN","future":{{{{Opaque}}}},"audio_file":"spoof","x-api-key-id":"spoof"}}}
            """, Gnani);
        var output = await GatewayTests.Success(response);
        var json = JsonNode.Parse(output)!;
        Assert.Equal("hello", (string?)json["text"]);
        Assert.Equal(Opaque, json["providerMetadata"]!["gnani"]!["future"]!.ToJsonString());
        Assert.DoesNotContain(Gnani.Item2, output);
    }

    [Fact]
    public async Task Gnani_Prismav3_accepts_OpenAI_multipart_without_a_language()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/stt/v3", request.Path);
            Assert.Contains("prisma-v3.0", request.RawBody);
            Assert.DoesNotContain("language_code", request.RawBody);
            Assert.Contains("transliterate", request.RawBody);
            return FixtureHost.Json("""{"transcript":"namaste","detected_language_code":"hi-IN"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("gnani/prisma-v3.0"), "model");
        form.Add(new StringContent("transliterate"), "format");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "hello.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Gnani);
        Assert.Equal("namaste", (string?)JsonNode.Parse(await GatewayTests.Success(response))!["text"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gnani_speech_translates_audio_config_and_named_events(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(stream ? "/api/v1/tts/sse" : "/api/v1/tts/inference", request.Path);
            Assert.Equal(Gnani.Item2, request.Headers["X-API-Key-ID"]);
            Assert.Equal("timbre-v3.0", (string?)request.Body!["model"]);
            Assert.Equal("hello", (string?)request.Body["text"]);
            Assert.Equal("mp3", (string?)request.Body["audio_config"]!["container"]);
            Assert.Equal(Opaque, request.Body["audio_config"]!["next"]!.ToJsonString());
            return stream ? Named("event: start\ndata: {}\n\nevent: chunk\ndata: {\"audio\":\"AQID\"}\n\nevent: complete\ndata: {\"trace\":7}\n\n")
                : Binary("audio/mpeg");
        });
        using var response = await host.PostAsync("/v1/audio/speech", $$$$"""
            {"model":"gnani/timbre-v3.0","input":"hello","voice":"fixture","response_format":"mp3",
             "stream_format":"{{{{(stream ? "sse" : "audio")}}}}","gnani":{"audio_config":{"next":{{{{Opaque}}}}}}}
            """, Gnani);
        if (stream)
        {
            var output = await GatewayTests.Success(response);
            Assert.Contains("AQID", output);
            Assert.Contains("speech.audio.done", output);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("audio/mpeg", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        }
    }

    [Theory]
    [InlineData(Chat, "cost", false)]
    [InlineData(Responses, "quality", true)]
    [InlineData(Messages, "balanced", false)]
    [InlineData(Web, "balanced", true)]
    public async Task GMICloud_autoroute_preserves_nested_metadata_after_the_finish_chunk(string route, string mode, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal((ConsoleHost, Router), (request.Host, request.Path));
            Assert.Equal("Bearer " + Gmi.Item2, request.Headers["Authorization"]);
            Assert.Equal(mode, (string?)request.Body!["mode"]);
            Assert.Equal(stream, (bool?)request.Body["stream"]);
            Assert.Equal(Opaque, request.Body["future"]!.ToJsonString());
            Assert.Null(request.Body["model"]);
            return stream ? Named("data: {\"id\":\"r1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"routed\"}}]}\n\n"
                + "data: {\"id\":\"r1\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
                + "event: routing_metadata\ndata: {\"selected_model\":\"a/b\",\"detail\":" + Opaque + ",\"api_key\":\"fixture-gmi\"}\n\ndata: [DONE]\n\n")
                : FixtureHost.Json($$$"""{"id":"r1","message":{"role":"assistant","content":"routed"},"routing_metadata":{"selected_model":"a/b","detail":{{{Opaque}}}}}""");
        });
        var body = GatewayTests.Request(route, $"gmicloud/autoroute-{mode}", stream);
        var options = JsonNode.Parse($$"""{"future":{{Opaque}},"mode":"spoof"}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { ["gmicloud"] = options };
        else body["gmicloud"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Gmi);
        var output = await GatewayTests.Success(response);
        Assert.Contains("routed", output);
        Assert.Contains("routing_metadata", output);
        Assert.Contains("a/b", output);
        Assert.DoesNotContain(Gmi.Item2, output);
    }

    [Fact]
    public async Task GMICloud_video_queue_is_stateless_and_inlines_assets_without_credentials()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Binary("video/mp4");
            }
            Assert.Equal(ConsoleHost, request.Host);
            Assert.Equal("Bearer " + Gmi.Item2, request.Headers["Authorization"]);
            if (request.Path == Queue)
            {
                Assert.Equal("vendor/MiniMax-H3", (string?)request.Body!["model"]);
                Assert.Equal("768P", (string?)request.Body["payload"]!["resolution"]);
                Assert.Equal(Opaque, request.Body["payload"]!["next"]!.ToJsonString());
                return FixtureHost.Json("""{"request_id":"video-123","status":"queued"}""");
            }
            Assert.Equal(Queue + "/video-123", request.Path);
            return ++polls == 1 ? FixtureHost.Json("""{"status":"running","percent":42}""")
                : FixtureHost.Json("""{"status":"finished","outcome":{"media_urls":[{"url":"https://cdn.example.com/video.mp4?signature=private"}],"future":true},"api_key":"fixture-gmi"}""");
        });
        using var started = await host.PostAsync("/api/videos", $$$$$"""
            {"model":"gmicloud/vendor/MiniMax-H3","prompt":"clouds","resolution":"1280x720",
             "providerOptions":{"gmicloud":{"model":"spoof","payload":{"next":{{{{{Opaque}}}}}}}}}
            """, Gmi);
        var operation = (string)JsonNode.Parse(await GatewayTests.Success(started))!["operation"]!;
        using var pending = await host.GetAsync("/api/videos/" + operation, Gmi);
        Assert.Equal("pending", (string?)JsonNode.Parse(await GatewayTests.Success(pending))!["status"]);
        using var completed = await host.GetAsync("/api/videos/" + operation, Gmi);
        var output = await GatewayTests.Success(completed);
        Assert.Contains("AQID", output);
        Assert.Contains("future", output);
        Assert.DoesNotContain("signature=private", output);
        Assert.DoesNotContain(Gmi.Item2, output);
    }

    [Fact]
    public async Task GMICloud_routes_language_and_video_using_the_native_catalog()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (ConsoleHost, "/api/v1/ie/requestqueue/apikey/models") => FixtureHost.Json("""{"model_ids":["provider/motion"]}"""),
            (Serving, "/v1/chat/completions") => FixtureHost.Json("""{"id":"chat","model":"provider/text","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"regular chat"},"finish_reason":"stop"}]}"""),
            (ConsoleHost, Queue) => FixtureHost.Json("""{"request_id":"v1","status":"queued"}"""),
            (ConsoleHost, Queue + "/v1") => FixtureHost.Json("""{"status":"finished","video_url":"https://cdn.example.com/video.mp4"}"""),
            ("cdn.example.com", "/video.mp4") => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync(Chat, GatewayTests.Request(Chat, "gmicloud/provider/text", false).ToJsonString(), Gmi);
        Assert.Contains("regular chat", await GatewayTests.Success(chat));
        using var video = await host.PostAsync(Web, GatewayTests.Request(Web, "gmicloud/provider/motion", true).ToJsonString(), Gmi);
        var wire = await GatewayTests.Success(video);
        Assert.Contains("providerExecuted", wire);
        Assert.Contains("AQID", wire);
        Assert.Single(host.Requests, request => request.Path.EndsWith("/apikey/models", StringComparison.Ordinal));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddMaritacaAI().AddGnani().AddGMICloud().AddStreaikReferences(),
            additionalHttpClients: ["maritacaai", "gnani", "gmicloud", "gmicloud-console", "gmicloud-assets"]);
    private static HttpResponseMessage Named(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
