using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class FlexGrundenHelmcodeTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string Models = "/v1/models";
    private const string Images = "/v1/images/generations";
    private const string Edits = "/v1/images/edits";
    private const string Audio = "/v1/audio/transcriptions";
    private const string Speech = "/v1/audio/speech";
    private const string Videos = "/v1/videos/generations";
    private const string ProviderOptions = "providerOptions";
    private const string Flex = "flexai";
    private const string Grunden = "grunden";
    private const string Helmcode = "helmcode";

    [Theory]
    [InlineData(Flex, Chat, Chat, false)]
    [InlineData(Flex, Responses, Responses, true)]
    [InlineData(Flex, Messages, Chat, true)]
    [InlineData(Flex, Vercel, Chat, true)]
    [InlineData(Grunden, Chat, Chat, true)]
    [InlineData(Grunden, Responses, Chat, false)]
    [InlineData(Grunden, Messages, Messages, true)]
    [InlineData(Grunden, Vercel, Chat, true)]
    [InlineData(Helmcode, Chat, Chat, false)]
    [InlineData(Helmcode, Responses, Chat, true)]
    [InlineData(Helmcode, Messages, Chat, false)]
    [InlineData(Helmcode, Vercel, Chat, true)]
    public async Task Text_uses_the_expected_native_protocol(string provider, string route, string upstreamRoute, bool stream)
    {
        await using var host = await Start();
        var body = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse("""{"future_option":{"depth":2}}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), Key(provider == Helmcode ? Flex : Helmcode), ("X-Grunden-Org", "test-org"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var upstream = Assert.Single(host.Requests.Where(x => x.Method == "POST"));
        Assert.Equal(upstreamRoute, upstream.Path);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal(2, (int?)upstream.Body["future_option"]?["depth"]);
        Assert.Equal($"Bearer {provider}-key", upstream.Headers["Authorization"]);
        Assert.Equal(provider == Grunden, upstream.Headers.ContainsKey("X-Grunden-Org"));
    }

    [Theory]
    [InlineData(Flex)]
    [InlineData(Grunden)]
    [InlineData(Helmcode)]
    public async Task Compatibility_chat_replays_native_reasoning_and_tool_call_ids(string provider)
    {
        await using var host = await Start(reply: request => request is { Path: Chat, Stream: true }
            ? FixtureHost.Sse("""
                {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Need the lookup first."}}]}
                """, """
                {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_native","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}
                """, "[DONE]") : Reply(request));
        var first = GatewayTests.Request(Vercel, $"{provider}/vendor/Model", true);
        using var firstResponse = await host.PostAsync(Vercel, first.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(firstResponse);
        var reasoning = GatewayTests.Part(wire, "reasoning-end")["providerMetadata"];
        var tool = GatewayTests.Part(wire, "tool-input-available");
        Assert.NotNull(reasoning);
        first["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "reasoning", ["text"] = "Need the lookup first.", ["providerMetadata"] = reasoning.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = tool["toolCallId"]!.DeepClone(),
                ["state"] = "output-available", ["input"] = new JsonObject(), ["output"] = "found",
                ["approval"] = new JsonObject { ["id"] = "call_native", ["approved"] = true } }) });
        using var second = await host.PostAsync(Vercel, first.ToJsonString(), Key(provider));
        await GatewayTests.Success(second);
        var replay = host.Requests.Last(x => x.Path == Chat).Body!["messages"]!.AsArray();
        var assistant = Assert.Single(replay, item => (string?)item?["role"] == "assistant");
        Assert.Equal("Need the lookup first.", (string?)assistant?["reasoning_content"]);
        Assert.Equal("call_native", (string?)assistant?["tool_calls"]?[0]?["id"]);
        Assert.Equal("call_native", (string?)Assert.Single(replay, item => (string?)item?["role"] == "tool")?["tool_call_id"]);
    }

    [Fact]
    public async Task Grunden_responses_sends_vision_input_to_chat_not_messages()
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Responses, """
            {"model":"grunden/vendor/Model","max_output_tokens":64,"input":[{"role":"user","content":[
             {"type":"input_text","text":"Describe this"},{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}]}
            """, Key(Grunden));
        await GatewayTests.Success(response);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(Chat, upstream.Path);
        Assert.Equal(64, (int?)upstream.Body?["max_tokens"]);
        var content = upstream.Body?["messages"]?[0]?["content"]!.AsArray();
        Assert.Equal("data:image/png;base64,AQID", (string?)Assert.Single(content!, x => (string?)x?["type"] == "image_url")?["image_url"]?["url"]);
    }

    [Fact]
    public async Task Flex_region_and_catalog_classification_do_not_drop_media_or_send_grunden_credentials()
    {
        await using var host = await Start(eu: true);
        using var response = await host.GetAsync(Models, Key(Flex), Key(Grunden), Key(Helmcode));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => Id(m) == "flexai/flux" && Type(m) == "image");
        Assert.Equal(new[] { "speech", "transcription" }, models.Where(m => Id(m) == "flexai/dual-audio").Select(Type).Order());
        Assert.Equal(4096, (int?)Assert.Single(models, m => Id(m) == "flexai/vendor/Model")!["context_window"]);
        Assert.Null(Assert.Single(models, m => Id(m) == "grunden/vendor/Model")!["pricing"]);
        Assert.Contains(models, m => Id(m) == "grunden/kb-whisper-large" && Type(m) == "transcription");
        Assert.Contains(models, m => Id(m) == "helmcode/kokoro" && Type(m) == "speech");
        Assert.Contains(models, m => Id(m) == "helmcode/flux-2-klein" && Type(m) == "image");
        Assert.Contains(models, m => Id(m) == "helmcode/qwen-image-2.1" && Type(m) == "image");
        Assert.DoesNotContain(models, m => Id(m) == "grunden/pii");
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal("Bearer flexai-key", Assert.Single(host.Requests, r => r.Host == "eu.api.flex.ai").Headers["Authorization"]);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "api.grunden.ai").Headers.ContainsKey("Authorization"));

        static string? Id(JsonNode? m) => (string?)m?["id"];
        static string? Type(JsonNode? m) => (string?)m?["type"];
    }

    [Theory]
    [InlineData(Flex, "Qwen3-Reranker-8B")]
    [InlineData(Grunden, "bge-reranker-v2-m3")]
    [InlineData(Helmcode, "rerank")]
    public async Task Reranking_uses_the_provider_contract(string provider, string model)
    {
        await using var host = await Start();
        var request = new JsonObject { ["model"] = $"{provider}/{model}", ["query"] = "needle",
            ["documents"] = JsonNode.Parse("""{"type":"text","values":["one","two"]}"""), ["topN"] = 1,
            [ProviderOptions] = new JsonObject { [provider] = new JsonObject { ["model"] = "wrong", ["top_n"] = 99 } } };
        using var response = await host.PostAsync("/api/rerank", request.ToJsonString(), Key(provider));
        var result = await Body(response);
        Assert.Equal(1, (int?)Assert.Single(result["ranking"]!.AsArray())!["index"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(2, upstream.Body![provider == Grunden ? "texts" : "documents"]!.AsArray().Count);
        Assert.Equal(provider == Grunden ? null : model, (string?)upstream.Body["model"]);
        Assert.Equal(provider == Grunden ? null : (int?)1, (int?)upstream.Body["top_n"]);
        Assert.NotNull(result["providerMetadata"]?[provider]);
    }

    [Theory]
    [InlineData(Flex, "bge-m3")]
    [InlineData(Grunden, "bge-m3")]
    [InlineData(Helmcode, "qwen3-embedding")]
    public async Task Embeddings_use_native_input_and_authentication(string provider, string model)
    {
        await using var host = await Start();
        using var response = await host.PostAsync("/v1/embeddings",
            $$"""{"model":"{{provider}}/{{model}}","input":["one","two"],"encoding_format":"float"}""", Key(provider));
        Assert.Equal(1, (await Body(response))["data"]!.AsArray().Count);
        var request = Assert.Single(host.Requests);
        Assert.Equal(model, (string?)request.Body!["model"]);
        Assert.Equal("float", (string?)request.Body["encoding_format"]);
        Assert.Equal($"Bearer {provider}-key", request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("flexai/flux", "image/png")]
    [InlineData("helmcode/flux-2-klein", "image/jpeg")]
    [InlineData("helmcode/qwen-image-2.1", "image/jpeg")]
    public async Task Image_models_work_in_compatibility_chat(string model, string mediaType)
    {
        await using var host = await Start();
        var input = GatewayTests.Request(Vercel, model, true);
        using var response = await host.PostAsync(Vercel, input.ToJsonString(), Key(model.Split('/')[0]));
        var stream = await GatewayTests.Success(response);
        Assert.Contains(mediaType, stream);
        Assert.Contains("tool-output-available", stream);
        Assert.Equal(Images, Assert.Single(host.Requests.Where(x => x.Method == "POST")).Path);
        Assert.DoesNotContain(host.Requests, r => r.Path == "/v1/images/models");
    }

    [Fact]
    public async Task Helmcode_only_edits_flux_and_forwards_multipart_options()
    {
        await using var host = await Start();
        using var edit = ImageForm("helmcode/flux-2-klein");
        using var response = await host.PostFormAsync(Edits, edit, Key(Helmcode));
        Assert.Equal("AQID", (string?)(await Body(response))["data"]?[0]?["b64_json"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(Edits, upstream.Path);
        Assert.Contains("flux-2-klein", upstream.RawBody);
        Assert.Contains("name=image", upstream.RawBody);
        Assert.Contains("b64_json", upstream.RawBody);
        using var unsupported = ImageForm("helmcode/qwen-image-2.1");
        using var rejected = await host.PostFormAsync(Edits, unsupported, Key(Helmcode));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Single(host.Requests);

        static MultipartFormDataContent ImageForm(string model)
        {
            var form = new MultipartFormDataContent { { new StringContent(model), "model" }, { new StringContent("night"), "prompt" } };
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(file, "image", "reference.png");
            return form;
        }
    }

    [Fact]
    public async Task Grunden_whisper_retains_words_and_the_gateway_never_asserts_diarization_on_the_callers_behalf()
    {
        await using var host = await Start();
        using var unsignedForm = AudioForm();
        using var noAttestation = await host.PostFormAsync(Audio + "?diarize=true&min_speakers=2", unsignedForm, Key(Grunden));
        Assert.Equal(HttpStatusCode.BadRequest, noAttestation.StatusCode);
        var upstream = Assert.Single(host.Requests);
        Assert.Contains("diarize=true", upstream.Path);
        Assert.Contains("min_speakers=2", upstream.Path);
        Assert.False(upstream.Headers.ContainsKey("X-Diarize-Attestation"));
        using var form = AudioForm();
        using var response = await host.PostFormAsync(Audio + "?diarize=true&min_speakers=2", form, Key(Grunden), ("X-Diarize-Attestation", "true"));
        var result = await Body(response);
        Assert.Equal("Hej världen", (string?)result["text"]);
        Assert.Equal(0.5, (double?)result["word_segments"]?[0]?["end"]);
        using var transcript = await host.PostAsync("/api/transcriptions",
            """{"model":"grunden/kb-whisper-large","audio":"AQID","mediaType":"audio/wav"}""", Key(Grunden));
        var normalized = await Body(transcript);
        Assert.Equal(1, (double?)normalized["segments"]?[0]?["endSecond"]);
        Assert.NotNull(normalized["providerMetadata"]?[Grunden]?["word_segments"]);

        static MultipartFormDataContent AudioForm()
        {
            var form = new MultipartFormDataContent { { new StringContent("grunden/kb-whisper-large"), "model" } };
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(file, "file", "clip.wav");
            return form;
        }
    }

    [Theory]
    [InlineData(Flex, "Kokoro-82M", "af_heart")]
    [InlineData(Grunden, "chatterbox", "Axel.wav")]
    [InlineData(Helmcode, "kokoro", "ef_dora")]
    public async Task Speech_preserves_audio_bytes_and_grundens_label(string provider, string model, string voice)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Speech,
            $$"""{"model":"{{provider}}/{{model}}","input":"read this","voice":"{{voice}}"}""", Key(provider));
        await GatewayTests.Success(response);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(provider == Grunden, response.Headers.Contains("X-AI-Generated"));
        Assert.Equal(voice, (string?)Assert.Single(host.Requests).Body!["voice"]);
    }

    [Theory]
    [InlineData(Flex, "Kokoro-82M", "af_heart")]
    [InlineData(Grunden, "chatterbox", "Axel.wav")]
    [InlineData(Helmcode, "kokoro", "ef_dora")]
    public async Task Compatibility_chat_emits_provider_executed_speech_and_forwards_the_voice(string provider, string model, string voice)
    {
        await using var host = await Start();
        var input = GatewayTests.Request(Vercel, $"{provider}/{model}", true);
        input["providerMetadata"] = new JsonObject { [provider] = new JsonObject { ["voice"] = voice } };
        using var response = await host.PostAsync(Vercel, input.ToJsonString(), Key(provider));
        var output = GatewayTests.Part(await GatewayTests.Success(response), "tool-output-available");
        Assert.True((bool?)output["providerExecuted"]);
        Assert.Equal("AQID", (string?)output["output"]?["content"]?[0]?["data"]);
        Assert.Equal(voice, (string?)Assert.Single(host.Requests).Body!["voice"]);
    }

    [Fact]
    public async Task Flex_video_returns_the_first_completed_clip_and_never_fetches_it_again_in_chat()
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "flexai/MiniMax-H3", true).ToJsonString(), Key(Flex));
        var stream = await GatewayTests.Success(response);
        Assert.Contains("video/mp4", stream);
        Assert.Contains("AQID", stream);
        Assert.Collection(host.Requests, r => Assert.Equal(Videos, r.Path), r => Assert.Equal(Videos + "/vid_fixture", r.Path));
    }

    [Fact]
    public async Task Flex_video_preserves_pending_failed_and_expired_job_outcomes()
    {
        var polled = 0;
        await using var host = await Start(reply: request => request.Path != Videos + "/vid_fixture" ? Reply(request) : ++polled switch
        {
            1 => FixtureHost.Json("""{"id":"vid_fixture","model":"MiniMax-H3","status":"processing"}"""),
            2 => FixtureHost.Json("""{"id":"vid_fixture","model":"MiniMax-H3","status":"failed","error":{"code":"failed","message":"Rendering failed"}}"""),
            _ => FixtureHost.Json("""{"error":"job_expired","message":"Pickup window passed"}""", HttpStatusCode.Gone)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"flexai/MiniMax-H3","prompt":"a wave","resolution":"512x768"}""", Key(Flex));
        var operation = (string)(await Body(start))["operation"]!;
        Assert.Equal(10, start.Headers.RetryAfter?.Delta?.TotalSeconds);
        Assert.Equal(512, (int?)Assert.Single(host.Requests).Body?["width"]);
        var path = "/api/videos/" + operation;
        using var pending = await host.GetAsync(path, Key(Flex));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        Assert.Equal(10, pending.Headers.RetryAfter?.Delta?.TotalSeconds);
        using var failed = await host.GetAsync(path, Key(Flex));
        Assert.Equal("Rendering failed", (string?)(await Body(failed))["error"]);
        using var expired = await host.GetAsync(path, Key(Flex));
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-key");

    private static async Task<JsonNode> Body(HttpResponseMessage response)
        => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(bool eu = false, Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply ?? Reply, configure: services => services.AddStreaikReferences(), flexGrundenHelmcode: true,
            configureHost: builder => { if (eu) builder.Configuration["Providers:flexai:Region"] = "EU"; });

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.flex.ai" or "eu.api.flex.ai", Models) => FixtureHost.Json("""
            {"data":[{"id":"vendor/Model","category":"vision","context_length":4096,"pricing":{"currency":"USD","prompt":"0.000002","completion":"0.000004"}},
             {"id":"flux","category":"image","is_ready":false},{"id":"dual-audio","category":"audio","input_modalities":["audio"],"output_modalities":["audio"]}]}
            """),
        ("api.grunden.ai", Models) => FixtureHost.Json("""
            {"data":[{"id":"vendor/Model","endpoint":"/v1/chat/completions","pricing":{"input_per_1m_tokens":{"currency":"EUR","amount":"1"}}},
            {"id":"kb-whisper-large","endpoint":"/v1/audio/transcriptions"},{"id":"pii","endpoint":"/v1/pii/redact"}]}
            """),
        ("api.helmcode.com", Models) => FixtureHost.Json("""{"data":[{"id":"vendor/Model"},{"id":"kokoro"}]}"""),
        (_, "/v1/embeddings") => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2}}"""),
        ("api.grunden.ai", "/v1/rerank") => FixtureHost.Json("""[{"index":1,"score":0.9},{"index":0,"score":0.5}]"""),
        (_, "/v1/rerank") => FixtureHost.Json("""{"results":[{"index":1,"relevance_score":0.9}]}"""),
        (_, Images or Edits) => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
        ("api.grunden.ai", var path) when path.StartsWith(Audio, StringComparison.Ordinal) && path.Contains("diarize=true")
            && request.Headers.GetValueOrDefault("X-Diarize-Attestation") != "true" => FixtureHost.Json("""{"error":{"message":"attestation required"}}""", HttpStatusCode.BadRequest),
        ("api.grunden.ai", var path) when path.StartsWith(Audio, StringComparison.Ordinal) => FixtureHost.Json("""
            {"segments":[{"start":0,"end":1,"text":" Hej"},{"start":1,"end":2,"text":" världen"}],"word_segments":[{"word":"Hej","start":0,"end":0.5}]}
            """),
        (_, Speech) => SpeechReply(request.Host == "api.grunden.ai"),
        (_, Videos) => FixtureHost.Json("""{"id":"vid_fixture","model":"MiniMax-H3","status":"queued"}""", HttpStatusCode.Accepted),
        (_, Videos + "/vid_fixture") => FixtureHost.Json("""{"id":"vid_fixture","model":"MiniMax-H3","status":"completed","data":[{"b64_json":"AQID","format":"mp4"}]}"""),
        _ => FixtureHost.Reply(request)
    };

    private static HttpResponseMessage SpeechReply(bool labeled)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        if (labeled) response.Headers.Add("X-AI-Generated", "true");
        return response;
    }
}
