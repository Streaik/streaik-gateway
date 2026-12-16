using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.TextSynth;
using Streaik.Providers.YouCom;
using Streaik.Providers.Yutori;

namespace Streaik.Gateway.Tests;

public sealed class TextSynthYouComYutoriTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Web = "/api/chat";
    private const string Opaque = "[false,null,9007199254740993,{\"nested\":true}]";
    private static readonly (string, string) TextSynth = ("x-textsynth-key", "fixture-textsynth");
    private static readonly (string, string) YouCom = ("x-youcom-key", "fixture-youcom");
    private static readonly (string, string) Yutori = ("x-yutori-key", "fixture-yutori");

    [Fact]
    public async Task Discovery_lists_models_with_their_capability_types()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Static catalogs must not call upstream."));
        using var response = await host.GetAsync("/v1/models", TextSynth, YouCom, Yutori);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Equal("speech", models["textsynth/parler_tts_large/Will"]);
        Assert.Equal("embedding", models["textsynth/bge_large_en_v1.5"]);
        Assert.Equal("image", models["textsynth/stable_diffusion"]);
        Assert.Equal("language", models["youcom/research-frontier"]);
        Assert.Equal("language", models["yutori/browser"]);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task TextSynth_adapts_native_completions_and_preserves_wire_metadata(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/engines/gptj_6B/completions", request.Path);
            Assert.Equal("Bearer fixture-textsynth", request.Headers["Authorization"]);
            Assert.Equal(stream, (bool?)request.Body!["stream"]);
            Assert.NotNull(request.Body["prompt"]);
            Assert.Equal(Opaque, request.Body["future_option"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            return stream
                ? new(HttpStatusCode.OK) { Content = new StringContent("{\"text\":\"hello\",\"reached_end\":false}\n\n{\"text\":\" world\",\"reached_end\":true,\"finish_reason\":\"stop\",\"input_tokens\":3,\"output_tokens\":2,\"future_wire\":true}\n\n", Encoding.UTF8, "application/json") }
                : FixtureHost.Json("""{"text":"hello world","reached_end":true,"finish_reason":"stop","input_tokens":3,"output_tokens":2,"future_wire":true}""");
        });
        var body = GatewayTests.Request(route, "textsynth/gptj_6B", stream);
        SetOptions(body, route, "textsynth", $$"""{"future_option":{{Opaque}},"api_key":"wrong"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), TextSynth);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("world", output);
        Assert.Contains("future_wire", output);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task TextSynth_translation_preserves_order_language_and_usage()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/engines/madlad400_7B/translate", request.Path);
            Assert.Equal("[\"fox\",\"dog\"]", request.Body!["text"]!.ToJsonString());
            Assert.Equal("auto", (string?)request.Body["source_lang"]);
            Assert.Equal("fr", (string?)request.Body["target_lang"]);
            Assert.Equal(3, (int?)request.Body["num_beams"]);
            Assert.False((bool?)request.Body["split_sentences"]);
            return FixtureHost.Json("""{"translations":[{"text":"renard","detected_source_lang":"en"},{"text":"chien","detected_source_lang":"en"}],"input_tokens":2,"output_tokens":4}""");
        });
        const string body = """{"model":"textsynth/madlad400_7B","messages":[{"role":"user","content":"fox"},{"role":"user","content":"dog"}],"providerOptions":{"textsynth":{"target_lang":"fr","num_beams":3,"split_sentences":false}}}""";
        using var response = await host.PostAsync(Chat, body, TextSynth);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("renard\nchien", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal(6, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal("en", (string?)result["providerMetadata"]!["textsynth"]!["translations"]![1]!["detected_source_lang"]);
    }

    [Theory]
    [InlineData("/v1/embeddings", "\"fox\"")]
    [InlineData("/api/embeddings", "[\"fox\"]")]
    public async Task TextSynth_embeddings_support_string_and_array_on_existing_routes(string route, string input)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/engines/bge_large_en_v1.5/embeddings", request.Path);
            Assert.Equal(input, request.Body!["input"]!.ToJsonString());
            Assert.Null(request.Body["model"]);
            return FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.125,-0.5]}],"future_wire":true}""");
        });
        var body = route.StartsWith("/v1/") ? $$"""{"model":"textsynth/bge_large_en_v1.5","input":{{input}}}"""
            : $$"""{"model":"textsynth/bge_large_en_v1.5","values":{{input}}}""";
        using var response = await host.PostAsync(route, body, TextSynth);
        var output = await GatewayTests.Success(response);
        Assert.Contains("[0.125,-0.5]", output);
        if (route.StartsWith("/api/")) Assert.Contains("future_wire", output);
    }

    [Fact]
    public async Task TextSynth_media_uses_native_image_speech_and_transcript_endpoints()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-textsynth", request.Headers["Authorization"]);
            switch (request.Path)
            {
                case "/v1/engines/stable_diffusion/text_to_image":
                    Assert.Equal(640, (int?)request.Body!["width"]);
                    Assert.Equal("rain", (string?)request.Body["negative_prompt"]);
                    return FixtureHost.Json("""{"images":[{"data":"AQID","seed":42}],"future_image":true}""");
                case "/v1/engines/parler_tts_large/speech":
                    Assert.Equal("Laura", (string?)request.Body!["voice"]);
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
                case "/v1/engines/whisper_large_v3/transcript":
                    Assert.Contains("audio/wav", request.RawBody);
                    Assert.Contains("en", request.RawBody);
                    return FixtureHost.Json("""{"text":"transcribed","language":"en","duration":1.25,"segments":[{"text":"transcribed","start":0,"end":1.25}]}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"textsynth/stable_diffusion","prompt":"a fox","size":"640x512","textsynth":{"negative_prompt":"rain"}}""", TextSynth);
        Assert.Contains("AQID", await GatewayTests.Success(image));
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"textsynth/parler_tts_large/Laura","input":"hello","voice":"Will"}""", TextSynth);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("textsynth/whisper_large_v3"), "model");
        form.Add(new StringContent("""{"textsynth":{"language":"en"}}"""), "providerOptions");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "test.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, TextSynth);
        Assert.Contains("transcribed", await GatewayTests.Success(transcription));
    }

    [Theory]
    [InlineData("answer", "/v1/answer", Chat)]
    [InlineData("research-deep", "/v1/research", Messages)]
    [InlineData("finance-exhaustive", "/v1/finance_research", Responses)]
    public async Task YouCom_preserves_native_options_and_response_data(string model, string path, string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(path, request.Path);
            Assert.Equal("fixture-youcom", request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal(Opaque, request.Body!["future_option"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            return model == "answer"
                ? FixtureHost.Json("""{"answer":"found it","citations":[{"source":"https://example.test/","excerpts":["snippet"]}],"api_key":"fixture-youcom","future_wire":true}""")
                : FixtureHost.Json("""{"output":{"content":{"found":true},"sources":[{"url":"https://example.test/","snippets":["snippet"]}]},"warnings":["test warning"],"future_wire":true}""");
        });
        var body = GatewayTests.Request(route, "youcom/" + model, false);
        SetOptions(body, route, "youcom", $$"""{"future_option":{{Opaque}},"api_key":"wrong"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), YouCom);
        var output = await GatewayTests.Success(response);
        Assert.Contains("future_wire", output);
        Assert.Contains("snippet", output);
        Assert.DoesNotContain("fixture-youcom", output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YouCom_frontier_uses_safe_SSE_and_falls_back_to_polling(bool terminalInStream)
    {
        const string terminal = """{"status":"completed","output":{"content":{"answer":"frontier result"},"sources":[{"url":"https://example.test/source"}]}}""";
        await using var host = await Start(request =>
        {
            Assert.Equal("api.you.com", request.Host);
            Assert.Equal("fixture-youcom", request.Headers["X-API-Key"]);
            return request.Path switch
            {
                "/v1/research" => FixtureHost.Json("""{"task_id":"test-task","stream_url":"https://unrelated.test/never-send-credentials"}"""),
                "/v1/research/test-task/stream" => terminalInStream
                    ? FixtureHost.Sse("""{"status":"running","current_step":"read"}""", terminal)
                    : FixtureHost.Sse("""{"status":"running","current_step":"read"}"""),
                "/v1/research/test-task" when !terminalInStream => FixtureHost.Json(terminal),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var response = await host.PostAsync(Web, GatewayTests.Request(Web, "youcom/research-frontier", true).ToJsonString(), YouCom);
        var output = await GatewayTests.Success(response);
        Assert.Contains(GatewayTests.ProviderProgress(output, "youcom"), part => (string?)part["progress"]?["current_step"] == "read");
        var structured = GatewayTests.Part(output, "finish")["messageMetadata"]?["providerMetadata"]?["youcom"]?["structured_output"];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"answer":"frontier result"}"""), structured));
        Assert.DoesNotContain(GatewayTests.StreamParts(output), part => ((string?)part["type"])?.StartsWith("tool-", StringComparison.Ordinal) == true);
        Assert.Contains("frontier result", output);
        Assert.Contains("source-url", output);
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    [Fact]
    public async Task Yutori_browser_emits_tool_sources_and_trajectory_and_resumes_without_posting_again()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("fixture-yutori", request.Headers["X-API-Key"]);
            switch (request.Path)
            {
                case "/v1/browsing/tasks":
                    Assert.Equal("https://example.test/", (string?)request.Body!["start_url"]);
                    Assert.Equal(Opaque, request.Body["future_option"]!.ToJsonString());
                    return FixtureHost.Json("""{"task_id":"browser-1","status":"queued","future_task":true}""");
                case "/v1/browsing/tasks/browser-1":
                    return FixtureHost.Json("""{"task_id":"browser-1","status":"succeeded","result":"browsed","structured_result":{"found":true},"updates":[{"citations":[{"url":"https://example.test/source"}]}]}""");
                case "/v1/browsing/tasks/browser-1/trajectory?output_type=json":
                    return FixtureHost.Json("""{"steps":[{"step":1,"image":"AQID","future_step":true}]}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        var body = GatewayTests.Request(Web, "yutori/browser", true);
        SetOptions(body, Web, "yutori", $$"""{"start_url":"https://example.test/","future_option":{{Opaque}}}""");
        using var response = await host.PostAsync(Web, body.ToJsonString(), Yutori);
        var output = await GatewayTests.Success(response);
        Assert.Contains(GatewayTests.ProviderProgress(output, "yutori"), part => (string?)part["task"]?["status"] == "queued");
        var structured = GatewayTests.Part(output, "finish")["messageMetadata"]?["providerMetadata"]?["yutori"]?["structured_result"];
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"found":true}"""), structured));
        Assert.Contains("tool-output-available", output);
        Assert.Contains("source-url", output);
        Assert.Contains("data:image/webp;base64,AQID", output);
        Assert.Contains("future_step", output);
        using var resumed = await host.PostAsync(Responses, """{"model":"yutori/browser","input":"Resume","yutori":{"task_id":"browser-1"}}""", Yutori);
        Assert.Contains("browsed", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    [Fact]
    public async Task Yutori_failed_task_keeps_the_native_diagnostic_and_tool_outcome()
    {
        await using var host = await Start(request => FixtureHost.Json(request.Method == "POST"
            ? """{"task_id":"research-1","status":"queued"}"""
            : """{"task_id":"research-1","status":"failed","rejection_reason":"fixture rejection","future_error":true}"""));
        using var response = await host.PostAsync(Responses, """{"model":"yutori/research","input":"Research this"}""", Yutori);
        var output = await GatewayTests.Success(response);
        Assert.Contains("fixture rejection", output);
        Assert.Contains("future_error", output);
        Assert.Contains("mcp_call", output);
    }

    [Fact]
    public async Task Yutori_cancellation_stops_polling_after_the_client_disconnects()
    {
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") firstPoll.TrySetResult();
            return FixtureHost.Json("""{"task_id":"running-research","status":"running"}""");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses)
        {
            Content = new StringContent("""{"model":"yutori/research","input":"Research this"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Yutori.Item1, Yutori.Item2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = host.Client.SendAsync(request, cancel.Token);
        await firstPoll.Task.WaitAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
        await Task.Delay(TimeSpan.FromMilliseconds(1300));
        Assert.Single(host.Requests, captured => captured.Method == "GET");
    }

    private static void SetOptions(JsonObject body, string route, string provider, string options)
        => body[route == Web ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = JsonNode.Parse(options) };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddTextSynth().AddYouCom().AddYutori(),
            additionalHttpClients: ["textsynth", "youcom", "yutori"]);
}
