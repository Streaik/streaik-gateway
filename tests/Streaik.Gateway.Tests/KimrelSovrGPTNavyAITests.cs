using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class KimrelSovrGPTNavyAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Images = "/v1/images/generations", Edits = "/v1/images/edits", Speech = "/v1/audio/speech", Transcript = "/v1/audio/transcriptions";
    private const string Model = "vendor/Model", Native = """{"nested":[null,false,9007199254740993,{"key":"value"}]}""";
    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");

    [Fact]
    public async Task Discovery_preserves_namespaces_types_and_credential_boundaries()
    {
        await using var host = await Start(sent => sent.Host switch
        {
            "kimrel.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"}]}"""),
            "sovrgpt.com" => FixtureHost.Json("""{"data":[{"id":"bge-reranker","display_name":"BGE","description":"Rank","type":"rerank"},{"id":"whisper-test"},{"id":"unsupported","type":"embedding"}]}"""),
            "api.navy" => FixtureHost.Json("""{"data":[{"id":"opaque-video","model_type":"text_to_video"},{"id":"text-embedding-test"},{"id":"eleven-tts"}]}"""),
            _ => throw new InvalidOperationException(sent.Host)
        });
        using var response = await host.GetAsync("/v1/models", Key("kimrel"), Key("sovrgpt"), Key("navyai"));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Equal("language", TypeOf("kimrel/vendor/Model"));
        Assert.Equal("reranking", TypeOf("sovrgpt/bge-reranker"));
        Assert.Equal("transcription", TypeOf("sovrgpt/whisper-test"));
        Assert.Equal("speech", TypeOf("sovrgpt/supertonic-3/voice/M1"));
        Assert.Equal("voice", (string?)Find("sovrgpt/supertonic-3/voice/M1")["tags"]![0]);
        Assert.DoesNotContain(models, row => (string?)row!["id"] == "sovrgpt/unsupported");
        Assert.Equal("video", TypeOf("navyai/opaque-video"));
        Assert.Equal("embedding", TypeOf("navyai/text-embedding-test"));
        Assert.Equal("speech", TypeOf("navyai/eleven-tts"));
        Assert.All(host.Requests, sent =>
        {
            if (sent.Host == "api.navy")
            {
                Assert.Equal("/v1/models", sent.Path);
                Assert.False(sent.Headers.ContainsKey("Authorization"));
            }
            else
            {
                Assert.Equal("/api/v1/models", sent.Path);
                Assert.Equal($"Bearer fixture-{sent.Host.Split('.')[0]}", sent.Headers["Authorization"]);
            }
        });
        JsonNode Find(string id) => Assert.Single(models, row => (string?)row!["id"] == id)!;
        string? TypeOf(string id) => (string?)Find(id)["type"];
    }

    [Theory]
    [InlineData("kimrel")]
    [InlineData("sovrgpt")]
    [InlineData("navyai")]
    public async Task Inference_does_not_use_another_providers_key(string provider)
    {
        await using var host = await Start(FixtureHost.Reply);
        var other = provider == "kimrel" ? "sovrgpt" : "kimrel";
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, $"{provider}/{Model}", false).ToJsonString(), Key(other));
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(host.Requests, sent => sent.Method == "POST" || sent.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("kimrel", Chat, false, Chat)]
    [InlineData("kimrel", Messages, false, Messages)]
    [InlineData("kimrel", Messages, true, Messages)]
    [InlineData("kimrel", Responses, true, Chat)]
    [InlineData("kimrel", Web, true, Chat)]
    [InlineData("sovrgpt", Chat, true, Chat)]
    [InlineData("sovrgpt", Messages, true, Chat)]
    [InlineData("sovrgpt", Responses, false, Chat)]
    [InlineData("sovrgpt", Web, true, Chat)]
    [InlineData("navyai", Chat, true, Chat)]
    [InlineData("navyai", Messages, false, Messages)]
    [InlineData("navyai", Responses, false, Responses)]
    [InlineData("navyai", Responses, true, Responses)]
    [InlineData("navyai", Web, true, Chat)]
    public async Task Text_routes_keep_native_options_and_reply_metadata(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(sent => FixtureHost.Reply(sent with { Path = sent.Path.StartsWith("/api/", StringComparison.Ordinal) ? sent.Path[4..] : sent.Path }));
        var request = GatewayTests.Request(route, $"{provider}/{Model}", stream);
        var options = JsonNode.Parse($$$"""{"native_option":{{{Native}}},"model":"wrong","stream":false,"authorization":"ignore"}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (upstream != Messages || !stream) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, candidate => candidate.Method == "POST");
        Assert.Equal(provider == "navyai" ? upstream : "/api" + upstream, sent.Path);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(Model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        MatchNative(sent.Body["native_option"]);
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        if (upstream == Messages) Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
    }

    [Fact]
    public async Task Kimrel_responses_replay_tools_over_chat_completions()
    {
        await using var host = await Start(sent => FixtureHost.Reply(sent with { Path = sent.Path[4..] }));
        using var response = await host.PostAsync(Responses, """
            {"model":"kimrel/vendor/Model","input":[{"role":"user","content":"Read"},
              {"type":"function_call","id":"fc_fixture","call_id":"call_fixture","name":"read","arguments":"{}"},
              {"type":"function_call_output","call_id":"call_fixture","output":"fixture output"}]}
            """, Key("kimrel"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api" + Chat, sent.Path);
        var turns = sent.Body!["messages"]!.AsArray();
        Assert.Equal("call_fixture", (string?)turns[1]!["tool_calls"]![0]!["id"]);
        Assert.Equal("call_fixture", (string?)turns[2]!["tool_call_id"]);
        Assert.Equal("fixture output", (string?)turns[2]!["content"]);
    }

    [Fact]
    public async Task SovrGPT_preserves_speech_voice_multipart_transcription_and_rerank_metadata()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/api/v1/audio/speech" => Binary("audio/wav"),
            "/api/v1/audio/transcriptions" => FixtureHost.Json($$"""{"text":"hello","language":"de","duration":1.5,"segments":[{"text":"hello","start":0,"end":1.5}],"native":{{Native}}}"""),
            "/api/v1/rerank" => FixtureHost.Json($$"""{"id":"rank-1","results":[{"index":1,"relevance_score":0.875}],"native":{{Native}}}"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var speech = await host.PostAsync(Speech, $$"""{"model":"sovrgpt/supertonic-3/voice/M1","input":"hello","voice":"ignored","instructions":"slowly","stream_format":"sse","sovrgpt":{"native":{{Native}},"language":"de"} }""", Key("sovrgpt"));
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        var speak = Assert.Single(host.Requests, sent => sent.Path.EndsWith("/speech", StringComparison.Ordinal)).Body!;
        Assert.Equal("supertonic-3", (string?)speak["model"]);
        Assert.Equal("M1", (string?)speak["voice"]);
        Assert.Equal("slowly", (string?)speak["instruction"]);
        Assert.Equal("de", (string?)speak["language"]);
        Assert.Null(speak["stream_format"]);
        MatchNative(speak["native"]);

        using var transcript = await host.PostAsync("/api/transcriptions", $$"""{"model":"sovrgpt/whisper-test","audio":"AQID","mediaType":"audio/wav","providerOptions":{"sovrgpt":{"native":{{Native}},"model":"ignore"} } }""", Key("sovrgpt"));
        MatchNative((await Body(transcript))["providerMetadata"]!["sovrgpt"]!["native"]);
        using var form = AudioForm("sovrgpt/whisper-test");
        using var streamed = await host.PostFormAsync(Transcript, form, Key("sovrgpt"));
        Assert.Contains("transcript.text.done", await GatewayTests.Success(streamed));
        Assert.All(host.Requests.Where(sent => sent.Path.EndsWith("/transcriptions", StringComparison.Ordinal)), sent =>
        {
            Assert.Contains("whisper-test", sent.RawBody);
            Assert.DoesNotContain("sovrgpt/whisper-test", sent.RawBody);
            Assert.DoesNotContain("name=stream", sent.RawBody);
        });

        using var ranking = await host.PostAsync("/api/rerank", $$"""{"model":"sovrgpt/bge-reranker","query":"test","documents":{"type":"text","values":["one","two"]},"topN":1,"providerOptions":{"sovrgpt":{"native":{{Native}},"query":"ignore"} } }""", Key("sovrgpt"));
        var result = await Body(ranking);
        Assert.Equal(0.875, (double?)result["ranking"]![0]!["relevanceScore"]);
        MatchNative(result["providerMetadata"]!["sovrgpt"]!["native"]);
        var rank = Assert.Single(host.Requests, sent => sent.Path.EndsWith("/rerank", StringComparison.Ordinal)).Body!;
        Assert.Equal("test", (string?)rank["query"]);
        Assert.Equal("[\"one\",\"two\"]", rank["documents"]!.ToJsonString());
        MatchNative(rank["native"]);
    }

    [Fact]
    public async Task NavyAI_inlines_image_assets_without_leaking_credentials_and_keeps_job_metadata()
    {
        await using var host = await Start(sent => sent.Host == "cdn.example.com" ? Binary("image/png") : sent.Path switch
        {
            Images => Accepted("""{"task_id":"image-1","status":"queued"}"""),
            Images + "/image-1" => FixtureHost.Json($$"""{"state":"done","result":{"data":[{"url":"https://cdn.example.com/result.png?signature=private","revised_prompt":"revised"}]},"native":{{Native}},"api_key":"fixture-navyai"}"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var response = await host.PostAsync(Edits, $$"""{"model":"navyai/gpt-image-test","prompt":"paint","images":[{"image_url":"https://input.example.com/reference.png"}],"stream":true,"navyai":{"sync":false,"native":{{Native}} } }""", Key("navyai"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", result);
        Assert.Contains("AQID", result);
        Assert.Contains("9007199254740993", result);
        Assert.DoesNotContain("signature=private", result);
        Assert.DoesNotContain("fixture-navyai", result);
        Assert.Collection(host.Requests,
            sent => { Assert.Equal("https://input.example.com/reference.png", (string?)sent.Body!["image_url"]); Assert.False((bool?)sent.Body["sync"]); MatchNative(sent.Body["native"]); },
            sent => { Assert.Equal(Images + "/image-1", sent.Path); Assert.Equal("Bearer fixture-navyai", sent.Headers["Authorization"]); },
            sent => { Assert.Equal("cdn.example.com", sent.Host); Assert.False(sent.Headers.ContainsKey("Authorization")); });
    }

    [Fact]
    public async Task NavyAI_routes_catalog_image_aliases_through_vercel_chat_and_honors_explicit_openai_urls()
    {
        const string url = "https://cdn.example.com/render.png?signature=private";
        await using var host = await Start(sent => sent.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"opaque-renderer","type":"image"}]}"""),
            Images when (string?)sent.Body!["response_format"] == "url" => FixtureHost.Json($$"""{"data":[{"url":"{{url}}"}]}"""),
            Images => FixtureHost.Json($$"""{"data":[{"b64_json":"AQID"}],"native":{{Native}},"usage":{"total_tokens":10} }"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        var request = GatewayTests.Request(Web, "navyai/opaque-renderer", true);
        request["providerMetadata"] = new JsonObject { ["navyai"] = new JsonObject { ["native"] = JsonNode.Parse(Native) } };
        using var chat = await host.PostAsync(Web, request.ToJsonString(), Key("navyai"));
        var chatResult = await GatewayTests.Success(chat);
        Assert.Contains("AQID", chatResult);
        Assert.Contains("9007199254740993", chatResult);
        var firstImage = Assert.Single(host.Requests, sent => sent.Path == Images);
        MatchNative(firstImage.Body!["native"]);
        Assert.Equal("opaque-renderer", (string?)firstImage.Body["model"]);

        using var generation = await host.PostAsync(Images, """{"model":"navyai/opaque-renderer","prompt":"paint","response_format":"url"}""", Key("navyai"));
        var data = await Body(generation);
        Assert.Equal(url, (string?)data["data"]![0]!["url"]);
        Assert.DoesNotContain("signature=private", data["providerMetadata"]!.ToJsonString());
        Assert.DoesNotContain(host.Requests, sent => sent.Host == "cdn.example.com");
    }

    [Fact]
    public async Task NavyAI_image_poll_cancels_without_resubmitting()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(sent =>
        {
            if (sent.Method != "POST") throw new InvalidOperationException("Cancellation must stop polling.");
            submitted.SetResult();
            return FixtureHost.Json("""{"id":"pending","status":"pending"}""");
        });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, Images)
        { Content = new StringContent("""{"model":"navyai/gpt-image-test","prompt":"paint"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add(Key("navyai").Item1, Key("navyai").Item2);
        var pending = host.Client.SendAsync(request, ct.Token);
        await submitted.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("POST", Assert.Single(host.Requests).Method);
    }

    [Fact]
    public async Task NavyAI_video_status_embeds_output_and_reports_failure()
    {
        var polls = 0;
        await using var host = await Start(sent => sent.Path switch
        {
            Images => FixtureHost.Json("""{"job_id":"video-1","status":"queued"}"""),
            Images + "/video-1" => FixtureHost.Json(++polls switch
            {
                1 => """{"state":"running"}""",
                2 => $$"""{"status":"succeeded","data":{"video_url":"data:video/webm;base64,AQID"},"native":{{Native}}}""",
                _ => """{"status":"failed","error":{"message":"render rejected"}}"""
            }),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var response = await host.PostAsync("/api/videos", $$"""{"model":"navyai/veo-test","prompt":"animate","duration":4,"providerOptions":{"navyai":{"native":{{Native}} } } }""", Key("navyai"));
        var started = await Body(response);
        var url = $"/api/videos/{(string?)started["operation"]}";
        using var pending = await host.GetAsync(url, Key("navyai"));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync(url, Key("navyai"));
        var done = await Body(completed);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)done["videos"]![0]!["mediaType"]);
        MatchNative(done["providerMetadata"]!["navyai"]!["native"]);
        using var failed = await host.GetAsync(url, Key("navyai"));
        Assert.Contains("render rejected", await GatewayTests.Success(failed));
        var start = Assert.Single(host.Requests, sent => sent.Method == "POST");
        Assert.False((bool?)start.Body!["sync"]);
        Assert.Equal(4, (int?)start.Body["seconds"]);
        MatchNative(start.Body["native"]);
    }

    [Fact]
    public async Task NavyAI_preserves_timestamped_speech_transcript_and_embedding_metadata()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            Speech => FixtureHost.Json($$"""{"audio_base64":"AQID","alignment":{{Native}},"authorization":"fixture-navyai"}"""),
            Transcript => FixtureHost.Json($$"""{"text":"hello","language":"en","duration":1,"native":{{Native}}}"""),
            "/v1/embeddings" => FixtureHost.Json($$"""{"object":"list","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"native":{{Native}}}"""),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"navyai/eleven-tts","text":"hi","voice":"voice-1","language":"en","outputFormat":"wav","providerOptions":{"navyai":{"with_timestamps":true}}}""", Key("navyai"));
        var voice = await Body(speech);
        Assert.Equal("AQID", (string?)voice["audio"]!["base64"]);
        Assert.Equal("mp3", (string?)voice["audio"]!["format"]);
        Assert.Equal("language", (string?)voice["warnings"]![0]!["feature"]);
        MatchNative(voice["providerMetadata"]!["navyai"]!["alignment"]);
        Assert.DoesNotContain("fixture-navyai", voice.ToJsonString());
        using var form = AudioForm("navyai/whisper-test");
        using var transcript = await host.PostFormAsync(Transcript, form, Key("navyai"));
        Assert.Contains("transcript.text.done", await GatewayTests.Success(transcript));
        using var embedding = await host.PostAsync("/api/embeddings", $$"""{"model":"navyai/text-embedding-test","values":["one"],"providerOptions":{"navyai":{"flag":{{Native}} } } }""", Key("navyai"));
        var result = await Body(embedding);
        MatchNative(result["response"]!["body"]!["native"]);
        MatchNative(Assert.Single(host.Requests, sent => sent.Path == "/v1/embeddings").Body!["flag"]);
        var audio = Assert.Single(host.Requests, sent => sent.Path == Speech).Body!;
        Assert.True((bool?)audio["with_timestamps"]);
        Assert.Null(audio["language"]);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static void MatchNative(JsonNode? value) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), value), value?.ToJsonString());
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    private static HttpResponseMessage Accepted(string payload)
    {
        var response = FixtureHost.Json(payload, HttpStatusCode.Accepted);
        response.Headers.RetryAfter = new(TimeSpan.Zero);
        return response;
    }

    private static MultipartFormDataContent AudioForm(string model)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        return form;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddKimrel().AddSovrGPT().AddNavyAI().AddStreaikReferences(),
            additionalHttpClients: ["kimrel", "sovrgpt", "navyai", "navyai-assets"]);
}
