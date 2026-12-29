using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SargalayLogicosNanoGPTTests
{
    private const string Nano = "nanogpt", Logicos = "logicosllmhub", Sargalay = "sargalay";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string Future = """{"nested":[false,7,null]}""";

    [Fact]
    public async Task Models_keep_provider_ids_and_separate_audio_capabilities()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" when r.Host == "api.sargalay.com" => FixtureHost.Json("""{"data":[{"id":"vendor/text","context_length":16384}]}"""),
            "/v1/models" when r.Host == "api.llmhub.one" => FixtureHost.Json("""[{"model_name":"text","display_name":"Display","max_tokens":8000},{"model_name":"paint","supports_image_generation":true},{"model_name":"emb","supports_embeddings":true}]"""),
            "/api/v1/models?detailed=true" => FixtureHost.Json("""{"data":[{"id":"vendor/text"},{"id":"vendor/embed","type":"embedding"}]}"""),
            "/api/v1/images/models" => FixtureHost.Json("""{"data":[{"id":"paint"}]}"""),
            "/api/v1/audio-models?detailed=true&type=all" => FixtureHost.Json("""{"data":[{"id":"voice","capabilities":{"text_to_speech":true,"speech_to_text":true}}]}"""),
            "/api/v1/video-models?detailed=true" => FixtureHost.Json("""{"data":[{"id":"film"}]}"""),
            "/api/v1/decision-models" => FixtureHost.Json("""{"data":[{"id":"judge"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key(Sargalay), Key(Logicos), Key(Nano));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m!["id"] == "sargalay/vendor/text");
        Assert.Contains(models, m => (string?)m!["id"] == "logicosllmhub/paint" && (string?)m["type"] == "image");
        Assert.DoesNotContain(models, m => (string?)m!["id"] == "logicosllmhub/emb");
        Assert.Contains(models, m => (string?)m!["id"] == "nanogpt/vendor/embed" && (string?)m["type"] == "embedding");
        Assert.Contains(models, m => (string?)m!["id"] == "nanogpt/judge" && (string?)m["type"] == "decision");
        Assert.Equal(new[] { "speech", "transcription" }, models.Where(m => (string?)m!["id"] == "nanogpt/voice")
            .Select(m => (string?)m!["type"]).Order().ToArray());
        Assert.Equal("Bearer key-sargalay", Assert.Single(host.Requests, r => r.Host == "api.sargalay.com").Headers["Authorization"]);
        Assert.All(host.Requests.Where(r => r.Host is "api.llmhub.one" or "nano-gpt.com"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData(Sargalay, Chat, false, Chat)]
    [InlineData(Sargalay, Responses, true, Chat)]
    [InlineData(Sargalay, Messages, false, Chat)]
    [InlineData(Sargalay, Web, true, Chat)]
    [InlineData(Logicos, Chat, true, Chat)]
    [InlineData(Logicos, Responses, false, Chat)]
    [InlineData(Logicos, Messages, true, Chat)]
    [InlineData(Logicos, Web, true, Chat)]
    [InlineData(Nano, Chat, false, "/api" + Chat)]
    [InlineData(Nano, Responses, false, "/api" + Responses)]
    [InlineData(Nano, Messages, false, "/api" + Messages)]
    [InlineData(Nano, Web, true, "/api" + Chat)]
    public async Task Text_uses_expected_upstream_and_preserves_scoped_payload(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(r => upstream switch
        {
            "/api" + Responses => FixtureHost.Json("""{"id":"resp_1","object":"response","created_at":1700000000,"model":"vendor/text","status":"completed","output":[{"type":"message","id":"m","role":"assistant","status":"completed","content":[{"type":"output_text","text":"hello","annotations":[]}]}],"future_response":true}"""),
            "/api" + Messages => FixtureHost.Json("""{"id":"m","type":"message","model":"vendor/text","role":"assistant","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":2},"future_response":true}"""),
            _ => r.Stream ? FixtureHost.Sse("""{"id":"c","object":"chat.completion.chunk","created":1700000000,"model":"vendor/text","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":null}]}""",
                """{"id":"c","object":"chat.completion.chunk","created":1700000000,"model":"vendor/text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
                : FixtureHost.Json("""{"id":"c","object":"chat.completion","created":1700000000,"model":"vendor/text","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future_response":true}""")
        });
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hi"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hi"}]}""",
            Web => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hi"}]}"""
        })!.AsObject();
        body["model"] = $"{provider}/vendor/text";
        var native = JsonNode.Parse($$"""{"future_option":{{Future}},"model":"ignored","stream":true}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = native };
        else { body[provider] = native; body["stream"] = stream; }
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (provider == Nano && route is Responses or Messages) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal($"Bearer key-{provider}", sent.Headers["Authorization"]);
        Assert.Equal("vendor/text", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.Equal(Future, sent.Body["future_option"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        if (upstream == "/api" + Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Images_keep_raw_metadata_inline_output_and_distinct_edit_wire_formats()
    {
        await using var host = await Start(r => r.Host == "cdn.example.test" ? Binary("image/png") : r.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json($$"""{"created":1,"data":[{"url":"https://cdn.example.test/img.png"}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5},"future":{{Future}}}"""),
            "/api/v1/images/generations" => FixtureHost.Json($$"""{"created":1,"data":[{"url":"data:image/png;base64,AQID"}],"future":{{Future}}}"""),
            "/api/v1/images/edits" => FixtureHost.Json($$"""{"created":1,"data":[{"base64":"AQID","content_type":"image/png"}],"future":{{Future}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var sdk = await host.PostAsync("/api/images", $$"""{"model":"logicosllmhub/paint","prompt":"draw","providerOptions":{"logicosllmhub":{"future":{{Future}}} } }""", Key(Logicos));
        var generated = await Body(sdk);
        Assert.Contains("AQID", generated["images"]!.ToJsonString());
        Assert.Equal(Future, generated["providerMetadata"]![Logicos]!["future"]!.ToJsonString());
        Assert.Equal(Future, Assert.Single(host.Requests, r => r.Host == "api.llmhub.one").Body!["future"]!.ToJsonString());
        Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example.test").Headers.ContainsKey("Authorization"));
        using var edit = await host.PostAsync("/v1/images/edits", """{"model":"nanogpt/paint","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true}""", Key(Nano));
        Assert.Contains("image_edit.completed", await GatewayTests.Success(edit));
        var uploaded = Assert.Single(host.Requests, r => r.Path == "/api/v1/images/edits");
        Assert.Contains("image[]", uploaded.RawBody);
        Assert.DoesNotContain("name=stream", uploaded.RawBody);
        using var reference = await host.PostAsync("/api/images", """{"model":"nanogpt/paint","prompt":"edit","files":[{"type":"file","mediaType":"image/png","data":"AQID"}]}""", Key(Nano));
        Assert.Contains("AQID", await GatewayTests.Success(reference));
        Assert.Equal("data:image/png;base64,AQID", (string?)Assert.Single(host.Requests, r => r.Path == "/api/v1/images/generations").Body!["imageDataUrl"]);
    }

    [Fact]
    public async Task NanoGPT_speech_streams_bytes_and_transcription_streams_a_batch_result()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/audio/speech" => Binary("audio/mpeg"),
            "/api/v1/audio/transcriptions" => FixtureHost.Json($$"""{"text":"hello","language":"en","duration":1,"segments":[{"text":"hello","start":0,"end":1}],"future":{{Future}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", $$"""{"model":"nanogpt/voice","voice":"nova","input":"hi","stream_format":"sse","nanogpt":{"future":{{Future}}} }""", Key(Nano));
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        var spoken = Assert.Single(host.Requests, r => r.Path == "/api/v1/audio/speech");
        Assert.True((bool?)spoken.Body!["stream"]);
        Assert.Null(spoken.Body["stream_format"]);
        Assert.Equal(Future, spoken.Body["future"]!.ToJsonString());
        using var transcript = await host.PostAsync("/api/transcriptions/stream", $$"""{"model":"nanogpt/voice","audio":"AQID","inputAudioFormat":{"type":"wav"},"providerOptions":{"nanogpt":{"future":{{Future}}} } }""", Key(Nano));
        var result = await GatewayTests.Success(transcript);
        Assert.Contains("hello", result);
        Assert.Contains(Future, result);
        Assert.Contains("segments", result);
        var audio = Assert.Single(host.Requests, r => r.Path == "/api/v1/audio/transcriptions");
        Assert.Contains(Future, audio.RawBody);
        Assert.Contains("verbose_json", audio.RawBody);
        Assert.DoesNotContain("name=stream", audio.RawBody);
    }

    [Theory]
    [InlineData("https://cdn.example.test/clip.mp4", true)]
    [InlineData("data:video/mp4;base64,AQID", false)]
    public async Task NanoGPT_video_polling_retains_job_metadata_and_downloads_without_the_key(string videoUrl, bool download)
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/api/generate-video" => FixtureHost.Json("""{"runId":"job/1"}"""),
            "/api/video/status?requestId=job%2F1" when ++polls == 1 => FixtureHost.Json("""{"data":{"status":"pending"}}"""),
            "/api/video/status?requestId=job%2F1" => FixtureHost.Json($$"""{"data":{"status":"completed","output":{"video":{"url":"{{videoUrl}}"} },"future":{{Future}} } }"""),
            "/clip.mp4" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$"""{"model":"nanogpt/film","prompt":"pan","duration":4,"providerOptions":{"nanogpt":{"future":{{Future}},"model":"no","stream":true} } }""", Key(Nano));
        var operation = (string)(await Body(start))["operation"]!;
        var submitted = Assert.Single(host.Requests);
        Assert.Equal("film", (string?)submitted.Body!["model"]);
        Assert.Equal("4", (string?)submitted.Body["duration"]);
        Assert.Null(submitted.Body["stream"]);
        Assert.Equal(Future, submitted.Body["future"]!.ToJsonString());
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key(Nano));
        Assert.DoesNotContain("AQID", await GatewayTests.Success(pending));
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key(Nano));
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(Future, result["providerMetadata"]![Nano]!["data"]!["future"]!.ToJsonString());
        if (download) Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example.test").Headers.ContainsKey("Authorization"));
        else Assert.DoesNotContain(host.Requests, r => r.Host == "cdn.example.test");
    }

    [Fact]
    public async Task NanoGPT_decisions_keep_typed_choices_and_embeddings_keep_extension_fields()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/decisions" => FixtureHost.Json($$"""{"id":"dec_1","model":"judge","usage":{"input_tokens":2,"output_tokens":1},"answers":{"question-0":{"type":"choice","choice":"option-1","probabilities":{"option-0":0.1,"option-1":0.9},"confidence":0.9} },"future":{{Future}}}"""),
            "/api/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"embed","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var decision = await host.PostAsync("/v1/decisions", $$"""{"model":"nanogpt/judge","input":"evidence","questions":[{"type":"choice","name":"pick","instructions":"Choose","choices":[{"value":"true"},{"value":true}]}],"nanogpt":{"future":{{Future}}} }""", Key(Nano));
        var answer = await Body(decision);
        Assert.True((bool?)answer["answers"]![0]!["choice"]);
        Assert.Equal(Future, answer["providerMetadata"]![Nano]!["future"]!.ToJsonString());
        var native = Assert.Single(host.Requests);
        Assert.Equal("evidence", (string?)native.Body!["state"]);
        Assert.Equal(Future, native.Body["future"]!.ToJsonString());
        using var embeddings = await host.PostAsync("/v1/embeddings", $$"""{"model":"nanogpt/embed","input":"hi","nanogpt":{"future":{{Future}}} }""", Key(Nano));
        Assert.Equal(0.5, (double?)(await Body(embeddings))["data"]![0]!["embedding"]![0]);
        Assert.Equal(Future, Assert.Single(host.Requests, r => r.Path == "/api/v1/embeddings").Body!["future"]!.ToJsonString());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddSargalay().AddLogicosLLMHub().AddNanoGPT(),
            additionalHttpClients: [Nano, Logicos, Sargalay, "nanogpt-delivery", "logicosllmhub-delivery"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"key-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(mime);
        return response;
    }
}
