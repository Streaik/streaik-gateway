using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Aderra;
using Streaik.Providers.Ditfa;
using Streaik.Providers.Speko;

namespace Streaik.Gateway.Tests;

public sealed class AderraSpekoDitfaTests
{
    private static readonly (string Name, string Value) Aderra = ("x-aderra-key", "ak_fixture");
    private static readonly (string Name, string Value) Ditfa = ("x-ditfa-key", "sk-dp-fixture");
    private static readonly (string Name, string Value) Speko = ("x-speko-key", "sk_live_fixture");

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"aderra/claude-test","messages":[{"role":"user","content":"Hi"}]}""")]
    [InlineData("/v1/responses", """{"model":"aderra/claude-test","input":"Hi","store":false}""")]
    [InlineData("/v1/messages", """{"model":"aderra/claude-test","max_tokens":32,"messages":[{"role":"user","content":"Hi"}]}""")]
    public async Task Aderra_uses_each_native_text_endpoint(string path, string body)
    {
        await using var host = await Start(request => request.Path == "/v1/usage/prices" ? FixtureHost.Json("{}") : FixtureHost.Reply(request));
        using var response = await host.PostAsync(path, body, Aderra);
        _ = await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, request => request.Path != "/v1/usage/prices");
        Assert.Equal(path, sent.Path);
        Assert.Equal("Bearer " + Aderra.Value, sent.Headers["Authorization"]);
        Assert.Equal("claude-test", (string?)sent.Body!["model"]);
    }

    [Fact]
    public async Task Aderra_music_keeps_text_and_the_provider_task_id()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/music", request.Path);
            Assert.Equal("aderra-music-timestamped-lyrics", (string?)request.Body!["model"]);
            Assert.Equal("prior-task", (string?)request.Body!["extras"]!["taskId"]);
            return FixtureHost.Json("""{"data":[{"text":"Chorus","task_id":"next-task"}]}""");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"aderra/aderra-music-timestamped-lyrics","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":""}]}],
             "providerMetadata":{"aderra":{"extras":{"taskId":"prior-task"}}}}
            """, Aderra);
        var result = await GatewayTests.Success(response);
        Assert.Contains("tool-output-available", result);
        Assert.Contains("Chorus", result);
        Assert.Contains("next-task", result);
    }

    [Fact]
    public async Task Aderra_api_chat_prefers_responses_for_language_turns()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/usage/prices" => FixtureHost.Json("{}"),
            "/v1/responses" => FixtureHost.Reply(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"aderra/claude-test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}
            """, Aderra);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("text-delta", stream);
        Assert.Single(host.Requests, request => request.Path == "/v1/responses");
    }

    [Fact]
    public async Task Aderra_image_edit_keeps_reference_order_and_price_ceiling()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/images/edits", request.Path);
            Assert.Equal("100000000", (string?)request.Body!["maxPriceMicro"]);
            Assert.Equal("[false,0,null]", request.Body["future_option"]?["values"]?.ToJsonString());
            Assert.Equal(new[] { "data:image/png;base64,AQID", "https://media.example.com/second.png" },
                request.Body!["images"]!.AsArray().Select(image => (string?)image));
            return FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}],"served_model":"actual","billed_micro":"100000000"}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"aderra/seedream-v5.5","prompt":"Combine","maxPriceMicro":"100000000","future_option":{"values":[false,0,null]},
             "images":[{"image_url":"data:image/png;base64,AQID"},{"image_url":"https://media.example.com/second.png"}]}
            """, Aderra);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
    }

    [Fact]
    public async Task Speko_discovers_routable_voices_and_returns_an_explicit_native_link()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tts/models" => FixtureHost.Json("""{"data":[{"id":"cartesia:sonic","model":"sonic","provider":"cartesia","routable":true},{"id":"other:model","routable":false}]}"""),
            "/v1/tts/voices?limit=100" => FixtureHost.Json("""
                {"data":[{"id":"cartesia:abc","model_id":"cartesia:sonic","name":"Voice","use_with":{"provider":"cartesia","model":"sonic","voice":"abc"}}]}
                """),
            "/v1/synthesize" => Speech(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var catalog = await host.GetAsync("/v1/models", Speko);
        var models = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        Assert.Contains(models, model => (string?)model!["id"] == "speko/cartesia:sonic/abc");
        Assert.DoesNotContain(models, model => (string?)model!["id"] == "speko/other:model");
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"speko/cartesia:sonic/abc","input":"Hi","speko":{"intent":{"language":"en-US"},"delivery":"link",
             "providerOptions":{"cartesia":{"test":true}},"future_option":{"items":[0,false,null]},"authorization":"ignored","MODEL":"ignored","text":"ignored"}}
            """, Speko);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("https://media.example.com/result.wav", (string?)result["url"]);

        static HttpResponseMessage Speech(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("cartesia:sonic", (string?)request.Body!["model"]);
            Assert.Equal("abc", (string?)request.Body!["voice"]);
            Assert.Equal("Hi", (string?)request.Body!["text"]);
            Assert.True((bool?)request.Body!["providerOptions"]!["cartesia"]!["test"]);
            Assert.Equal("[0,false,null]", request.Body["future_option"]?["items"]?.ToJsonString());
            Assert.False(request.Body.AsObject().ContainsKey("authorization"));
            Assert.False(request.Body.AsObject().ContainsKey("MODEL"));
            return FixtureHost.Json("""{"url":"https://media.example.com/result.wav","contentType":"audio/wav","sizeBytes":3}""");
        }
    }

    [Fact]
    public async Task Speko_compatibility_speech_preserves_future_fields_inside_the_selected_native_request()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/synthesize", request.Path);
            Assert.Equal("Read me", (string?)request.Body!["text"]);
            Assert.Equal("en-US", (string?)request.Body!["intent"]!["language"]);
            Assert.Equal("[0,false,null]", request.Body["future_option"]?["values"]?.ToJsonString());
            Assert.False(request.Body.AsObject().ContainsKey("language"));
            Assert.False(request.Body.AsObject().ContainsKey("input"));
            return Audio("audio/wav");
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"speko/synthesize","text":"Read me","language":"en-US","providerOptions":{
              "speko":{"future_option":{"values":[0,false,null]},"input":"ignored"},"other":{"ignored":true}}}
            """, Speko);
        _ = await GatewayTests.Success(response);
    }

    [Fact]
    public async Task Aderra_video_uses_exact_upload_id_and_never_resubmits_generation()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos/uploads" => FixtureHost.Json("""{"id":"372","duration_seconds":3}""", HttpStatusCode.Created),
            "/v1/videos/generations" => (string?)request.Body!["source_video_ref"] == "372" && (string?)request.Body!["mode"] == "upscale"
                ? FixtureHost.Json("""{"created":1,"data":[{"url":"https://media.example.com/result.mp4","mode":"upscale","billed_seconds":3}]}""")
                : throw new InvalidOperationException("Generation received the wrong upload ID or mode."),
            "/result.mp4" => Audio("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/videos", """
            {"model":"aderra/seedvr2-1080p","providerOptions":{"aderra":{"mode":"upscale"}},
             "inputReferences":[{"type":"file","mediaType":"video/mp4","data":"AQID"}]}
            """, Aderra);
        var start = JsonNode.Parse(await GatewayTests.Success(response))!;
        var operation = (string)start["operation"]!;
        using var status = await host.GetAsync("/api/videos/" + operation, Aderra);
        var done = JsonNode.Parse(await GatewayTests.Success(status))!;
        Assert.Equal("completed", (string?)done["status"]);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.Equal(3, (int?)done["providerMetadata"]!["aderra"]!["data"]![0]!["billed_seconds"]);
        Assert.Single(host.Requests, request => request.Path == "/v1/videos/generations");
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Ditfa_discovery_is_public_and_stream_keeps_usage_and_charge_receipt()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/models")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return FixtureHost.Json("""{"data":[{"id":"openai/gpt-4o-mini","author":"openai","pricing":{"prompt":"0.000000155","completion":"0.000000618","input_cache_read":"0.0000000773"}}]}""");
            }
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer " + Ditfa.Value, request.Headers["Authorization"]);
            Assert.Equal("openai/gpt-4o-mini", (string?)request.Body!["model"]);
            Assert.Null(request.Body!["stream_options"]);
            Assert.Equal(true, (bool?)request.Body!["ditfa"]!["allow_paid"]);
            Assert.Equal("[false,0,null]", request.Body["ditfa"]!["future_option"]?.ToJsonString());
            var result = FixtureHost.Sse("""{"id":"chunk","model":"openai/gpt-4o-mini","choices":[{"index":0,"delta":{"content":"Hi"},"finish_reason":"stop"}]}""",
                """{"id":"chunk","model":"openai/gpt-4o-mini","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":1,"total_tokens":5}}""", "[DONE]");
            result.Headers.Add("x-ditfa-generation-id", "gen-fixture");
            result.Headers.Add("x-ditfa-charge-mode", "paid");
            return result;
        });
        using var catalog = await host.GetAsync("/v1/models", Ditfa);
        var models = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        var model = Assert.Single(models, model => (string?)model!["id"] == "ditfa/openai/gpt-4o-mini");
        Assert.Equal(0.000000155m, (decimal?)model!["pricing"]!["input"]);
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"ditfa/openai/gpt-4o-mini","messages":[{"role":"user","content":"Hi"}],"stream":true,"stream_options":{"include_usage":true},"ditfa":{"allow_paid":true,"future_option":[false,0,null]}}
            """, Ditfa);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("gen-fixture", stream);
        Assert.Contains("total_tokens", stream);
        using var compatible = await host.PostAsync("/api/chat", """
            {"model":"ditfa/openai/gpt-4o-mini","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}],
             "providerMetadata":{"ditfa":{"allow_paid":true,"future_option":[false,0,null]}}}
            """, Ditfa);
        Assert.Contains("Hi", await GatewayTests.Success(compatible));
        Assert.Equal("[false,0,null]", host.Requests.Last().Body?["ditfa"]?["future_option"]?.ToJsonString());
    }

    [Fact]
    public async Task Speko_bridges_completion_without_treating_server_tools_as_client_calls()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/complete", request.Path);
            Assert.Equal("Bearer " + Speko.Value, request.Headers["Authorization"]);
            Assert.Equal("en-US", (string?)request.Body!["intent"]!["language"]);
            Assert.Equal("enough", (string?)request.Body!["messages"]![2]!["content"]);
            Assert.Equal("prior", (string?)request.Body!["messages"]![2]!["toolCallId"]);
            return FixtureHost.Sse("""{"type":"meta","provider":"openai","model":"gpt-test","hop":0,"failoverCount":0}""",
                """{"type":"server_tool_call","id":"internal","name":"retrieve","status":"completed"}""",
                """{"type":"delta","text":"Hi"}""",
                """{"type":"done","text":"Hi","provider":"openai","model":"gpt-test","failoverCount":0,"usage":{"promptTokens":4,"completionTokens":1}}""");
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"speko/complete","stream":true,"stream_options":{"include_usage":true},"speko":{"intent":{"language":"en-US"}},
             "messages":[{"role":"user","content":"Hi"},{"role":"assistant","tool_calls":[{"type":"function","id":"prior","function":{"name":"test","arguments":"{}"}}]},
             {"role":"tool","tool_call_id":"prior","content":"enough"}]}
            """, Speko);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("serverToolCalls", stream);
        Assert.DoesNotContain("\"tool_calls\":[", stream);
        Assert.Contains("total_tokens", stream);
    }

    [Fact]
    public async Task Speko_transcription_posts_binary_and_preserves_terminal_word_timestamps()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Equal("{\"language\":\"en-US\"}", request.Headers["x-speko-intent"]);
            Assert.Contains("wordTimestamps", request.Headers["x-speko-stt-options"]);
            Assert.Null(request.Body);
            return FixtureHost.Sse("""{"type":"transcript","text":"Hi","isFinal":true}""",
                """{"type":"done","text":"Hi","provider":"gemini","model":"gemini-transcribe-1","words":[{"text":"Hi","start":0.1,"end":0.3}]}""");
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"speko/transcribe","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"speko":{"intent":{"language":"en-US"},"sttOptions":{"wordTimestamps":true}}}}
            """, Speko);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("Hi", (string?)result["text"]);
        Assert.Equal(0.1, (double?)result["segments"]![0]!["startSecond"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"speko/complete","messages":[{"role":"user","content":"Hi"}]}""")]
    [InlineData("/v1/chat/completions", """{"model":"speko/complete","messages":[{"role":"user","content":"Hi"}],"speko":{"intent":{"region":"global"}}}""")]
    [InlineData("/v1/audio/speech", """{"model":"speko/synthesize","input":"Hi"}""")]
    [InlineData("/api/transcriptions", """{"model":"speko/transcribe","audio":"AQID","mediaType":"audio/wav"}""")]
    public async Task Speko_requires_explicit_intent_language(string route, string body)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Missing language must not reach Speko."));
        using var response = await host.PostAsync(route, body, Speko);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("intent.language", await response.Content.ReadAsStringAsync());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddAderra().AddSpeko().AddDitfa(),
            additionalHttpClients: ["aderra", "aderra-assets", "speko", "speko-assets", "ditfa"]);

    private static HttpResponseMessage Audio(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
