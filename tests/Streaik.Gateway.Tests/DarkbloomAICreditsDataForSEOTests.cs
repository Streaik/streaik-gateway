using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class DarkbloomAICreditsDataForSEOTests
{
    private static readonly (string, string) Darkbloom = ("X-Darkbloom-Key", "dark-fixture");
    private static readonly (string, string) AICredits = ("X-Aicredits-Key", "credit-fixture");
    private static readonly (string, string) DataForSEO = ("X-Dataforseo-Key", "Zml4dHVyZTpwYXNz");
    private const string DataResult = """
        {"status_code":20000,"trace":{"values":[true,null]},"tasks":[{"status_code":20000,"id":"task_1","result":[{
         "model_name":"shared","input_tokens":12,"output_tokens":6,"reasoning_tokens":2,"items":[
         {"type":"reasoning","sections":[{"text":"Compare sources"}]},
         {"type":"message","sections":[{"text":"Read this source","annotations":[
          {"url":"https://example.com/article","title":"Source","start_index":0,"end_index":4}]}]}]}]}]}
        """;

    [Fact]
    public async Task Catalogs_preserve_model_limits_and_platform_collisions()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.darkbloom.dev", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/model","name":"Dark","context_length":32768,"max_output_length":8192,
                   "pricing":{"prompt":"0.000001","completion":"0.000002","input_cache_read":"0.0000005"}}]}
                """),
            ("api.aicredits.in", "/api/models") => FixtureHost.Json("""{"data":[{"id":"openai/whisper-1","provider":"openai","name":"Whisper"}]}"""),
            ("api.dataforseo.com", var path) when path.EndsWith("/models", StringComparison.Ordinal) => FixtureHost.Json("""
                {"status_code":20000,"tasks":[{"status_code":20000,"result":[{"model_name":"shared"},{"model_name":"shared"}]}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Darkbloom, AICredits, DataForSEO);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        var dark = models["darkbloom/vendor/model"]!;
        Assert.Equal(32768, (int)dark["context_window"]!);
        Assert.Equal(8192, (int)dark["max_tokens"]!);
        Assert.Equal(0.0000005m, (decimal)dark["pricing"]!["input_cache_read"]!);
        Assert.Equal("transcription", (string?)models["aicredits/openai/whisper-1"]!["type"]);
        foreach (var platform in new[] { "chat_gpt", "claude", "gemini", "perplexity" })
            Assert.Equal(platform, (string?)models[$"dataforseo/{platform}/shared"]!["owned_by"]);
        Assert.Equal(4, host.Requests.Count(r => r.Headers.GetValueOrDefault("Authorization") == "Basic Zml4dHVyZTpwYXNz"));
        Assert.False(Assert.Single(host.Requests, r => r.Path == "/api/models").Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Darkbloom_streaming_messages_keep_the_verified_chat_bridge()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync("/v1/messages", GatewayTests.Request("/v1/messages", "darkbloom/vendor/chat", true).ToJsonString(), Darkbloom);
        Assert.Contains("message_stop", await GatewayTests.Success(response));
        Assert.Equal("/v1/chat/completions", Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData("darkbloom", "api.darkbloom.dev", "dark-fixture")]
    [InlineData("aicredits", "api.aicredits.in", "credit-fixture")]
    public async Task Compatible_text_retains_native_fields_on_chat_responses_and_messages(string provider, string origin, string key)
    {
        await using var host = await Start(r => r.Path == "/api/models" ? FixtureHost.Json("""{"data":[]}""") : FixtureHost.Reply(r));
        var auth = provider == "darkbloom" ? Darkbloom : AICredits;
        var options = """{"extra":{"x":[true,null]},"authorization":"wrong","model":"wrong","stream":false}""";
        using var chat = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"{{{provider}}}/vendor/chat","stream":true,"messages":[{"role":"user","content":"hello"}],"{{{provider}}}":{{{options}}}}
            """, auth);
        var chatEvents = await GatewayTests.Success(chat);
        Assert.Contains("\"future_response\":true", chatEvents);
        Assert.Contains("[DONE]", chatEvents);

        using var responses = await host.PostAsync("/v1/responses", $$$"""
            {"model":"{{{provider}}}/vendor/chat","input":"hello","stream":true,"{{{provider}}}":{{{options}}}}
            """, auth);
        var responseEvents = await GatewayTests.Success(responses);
        Assert.Contains("response.completed", responseEvents);
        Assert.Contains("\"future_response\":true", responseEvents);

        using var messages = await host.PostAsync("/v1/messages", $$$"""
            {"model":"{{{provider}}}/vendor/chat","max_tokens":50,"messages":[{"role":"user","content":"hello"}],"{{{provider}}}":{{{options}}}}
            """, auth);
        Assert.Contains("hello", await GatewayTests.Success(messages));
        var calls = host.Requests.Where(r => r.Method == "POST").ToArray();
        Assert.Equal(new[] { "/v1/chat/completions", "/v1/responses", provider == "darkbloom" ? "/v1/messages" : "/v1/chat/completions" }, calls.Select(r => r.Path));
        if (provider == "darkbloom") Assert.False(calls[2].Headers.ContainsKey("x-api-key"));
        Assert.All(calls, r =>
        {
            Assert.Equal(origin, r.Host);
            Assert.Equal($"Bearer {key}", r.Headers["Authorization"]);
            Assert.Equal("vendor/chat", (string?)r.Body!["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"x":[true,null]}"""), r.Body["extra"]));
            Assert.Null(r.Body["authorization"]);
        });
        Assert.True(calls[0].Stream);
        Assert.True(calls[1].Stream);
    }

    [Fact]
    public async Task AICredits_media_preserves_nested_data_and_never_sends_credentials_to_image_delivery()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""
                {"model":"embed","data":[{"index":0,"embedding":[0.25,0.75],"object":"embedding"}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"values":[true,null]}}
                """),
            "/v1/images/generations" => FixtureHost.Json("""
                {"created":1,"data":[{"url":"https://cdn.example/image.png","native":{"item":[1,null]}},{"b64_json":"AQID"}],"trace":{"values":[true,null]}}
                """),
            "/image.png" => Binary("image/png"),
            "/v1/audio/speech" => Binary("audio/mpeg"),
            "/v1/audio/transcriptions" => FixtureHost.Json("""
                {"text":"All done","language":"en","duration":1.5,"segments":[{"start":0,"end":1.5,"text":"All done"}],"trace":{"values":[true,null]}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });

        using var embedding = await host.PostAsync("/api/embeddings", """{"model":"aicredits/embed","values":["hello"]}""", AICredits);
        Assert.True((bool)(await Body(embedding))["response"]!["body"]!["trace"]!["values"]![0]!);

        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"aicredits/gpt-image-test","prompt":"A river","n":2,"stream":true,"aicredits":{"extra":{"v":[1,null]},"model":"wrong","stream":true}}
            """, AICredits);
        var images = await GatewayTests.Success(image);
        Assert.Equal(2, images.Split('\n').Count(line => line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("image_generation.completed")));
        Assert.Contains("\"native\":{\"item\":[1,null]}", images);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example").Headers.ContainsKey("Authorization"));
        var imageCall = Assert.Single(host.Requests, r => r.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)imageCall.Body!["response_format"]);
        Assert.Equal("gpt-image-test", (string?)imageCall.Body["model"]);
        Assert.Null(imageCall.Body["stream"]);

        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"aicredits/tts-1","input":"Read this","voice":"alloy","stream_format":"sse","aicredits":{"accent":{"v":[1,null]}}}
            """, AICredits);
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("speech.audio.delta", audio);
        Assert.Contains("speech.audio.done", audio);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"v":[1,null]}"""),
            Assert.Single(host.Requests, r => r.Path == "/v1/audio/speech").Body!["accent"]));

        using var transcribe = await host.PostAsync("/api/transcriptions", """
            {"model":"aicredits/whisper-1","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"aicredits":{"extra":{"v":[1,null]},"language":"en","input_audio":{"data":"wrong"}}}}
            """, AICredits);
        var result = await Body(transcribe);
        Assert.Equal("All done", (string?)result["text"]);
        Assert.True((bool)result["providerMetadata"]!["aicredits"]!["trace"]!["values"]![0]!);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/audio/transcriptions").Body!;
        Assert.Equal("AQID", (string?)sent["input_audio"]!["data"]);
        Assert.Equal("wav", (string?)sent["input_audio"]!["format"]);
        Assert.Equal(1, (int)sent["extra"]!["v"]![0]!);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav");
        form.Add(new StringContent("aicredits/whisper-1"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("0.25"), "temperature");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, AICredits);
        var events = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
        Assert.Equal(0.25, (double)host.Requests.Last().Body!["temperature"]!);
    }

    [Fact]
    public async Task DataForSEO_maps_live_responses_and_raw_fields_without_sending_stream_controls()
    {
        await using var host = await Start(_ => FixtureHost.Json(DataResult));
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"dataforseo/perplexity/shared","instructions":"Be brief","input":[
             {"role":"user","content":"First"},{"role":"assistant","content":"Reply"},{"role":"user","content":"Now"}],
             "max_output_tokens":50,"dataforseo":{"model_name":"wrong","authorization":"wrong","extra":{"v":[1,null]},"stream":true}}
            """, DataForSEO);
        var result = await Body(response);
        Assert.Equal("Compare sources", (string?)result["output"]![0]!["summary"]![0]!["text"]);
        Assert.Equal("https://example.com/article", (string?)result["output"]![1]!["content"]![0]!["annotations"]![0]!["url"]);
        Assert.Equal(18, (int)result["usage"]!["total_tokens"]!);
        Assert.Equal(2, (int)result["usage"]!["output_tokens_details"]!["reasoning_tokens"]!);
        Assert.True((bool)result["providerMetadata"]!["dataforseo"]!["raw"]!["trace"]!["values"]![0]!);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v3/ai_optimization/perplexity/llm_responses/live", upstream.Path);
        Assert.Equal("Basic Zml4dHVyZTpwYXNz", upstream.Headers["Authorization"]);
        var task = Assert.Single(upstream.Body!.AsArray())!;
        Assert.Equal("shared", (string?)task["model_name"]);
        Assert.Equal("Be brief", (string?)task["system_message"]);
        Assert.Equal("Now", (string?)task["user_prompt"]);
        Assert.Equal("ai", (string?)task["message_chain"]![1]!["role"]);
        Assert.Equal(50, (int)task["max_output_tokens"]!);
        Assert.Equal(1, (int)task["extra"]!["v"]![0]!);
        Assert.Null(task["authorization"]);
        Assert.Null(task["stream"]);
    }

    [Theory]
    [InlineData("/v1/responses", "\"input\":\"hi\",\"stream\":true,\"dataforseo\":{\"custom\":[1,null]}", "response.output_text.annotation.added", "response.completed")]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"stream\":true,\"dataforseo\":{\"custom\":[1,null]}", "Read this source", "[DONE]")]
    [InlineData("/v1/messages", "\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"max_tokens\":20,\"stream\":true,\"dataforseo\":{\"custom\":[1,null]}", "thinking_delta", "message_stop")]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hi\"}]}],\"providerMetadata\":{\"dataforseo\":{\"custom\":[1,null]}}", "reasoning-delta", "finish")]
    public async Task DataForSEO_streams_completed_result_on_existing_text_surfaces(string path, string fields, string delta, string terminal)
    {
        await using var host = await Start(_ => FixtureHost.Json(DataResult));
        using var response = await host.PostAsync(path, $$"""
            {"model":"dataforseo/chat_gpt/shared",{{fields}}}
            """, DataForSEO, ("anthropic-version", "2023-06-01"));
        var events = await GatewayTests.Success(response);
        Assert.Contains(delta, events);
        Assert.Contains(terminal, events);
        Assert.Contains("\"trace\":{\"values\":[true,null]}", events);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(1, (int)sent.Body![0]!["custom"]![0]!);
        Assert.False(sent.Stream);
    }

    [Fact]
    public async Task DataForSEO_rejects_stateful_or_structured_requests_before_calling_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("No upstream request expected."));
        using var stored = await host.PostAsync("/v1/responses", """
            {"model":"dataforseo/gemini/shared","input":"hello","previous_response_id":"previous"}
            """, DataForSEO);
        Assert.Equal(HttpStatusCode.BadRequest, stored.StatusCode);
        using var schema = await host.PostAsync("/v1/responses", """
            {"model":"dataforseo/gemini/shared","input":"hello","text":{"format":{"type":"json_object"}}}
            """, DataForSEO);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, schema.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, darkbloomAICreditsDataForSEO: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response)
        => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
