using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class WiseRouterXpersonaXiaomiMIMOTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private static readonly (string, string) Wise = ("X-WiseRouter-Key", "fixture-wise"), Xpersona = ("X-Xpersona-Key", "fixture-xpersona"),
        Mimo = ("X-XiaomiMIMO-Key", "fixture-mimo");

    [Fact]
    public async Task Discovery_lists_native_ids_router_aliases_and_audio_capabilities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.wiserouter.ai" => FixtureHost.Json("""{"models":[{"id":"vendor/model","name":"Model","creator":"Vendor"},{"id":"balanced"}]}"""),
            "www.xpersona.co" => FixtureHost.Json("""{"data":[{"id":"vendor/model","owned_by":"Vendor","context_length":65536,"max_completion_tokens":2048}]}"""),
            _ => FixtureHost.Json("""{"data":[{"id":"mimo-v2.5-pro"},{"id":"mimo-v2.5-tts"},{"id":"mimo-v2.5-tts-voicedesign"},{"id":"mimo-v2.5-tts-voiceclone"},{"id":"mimo-v2.5-asr"}]}""")
        });
        using var response = await host.GetAsync("/v1/models", Wise, Xpersona, Mimo);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal("Vendor", (string?)models["wiserouter/vendor/model"]!["owned_by"]);
        foreach (var alias in new[] { "balanced", "efficient", "powerful" }) Assert.Contains("wiserouter/" + alias, models.Keys);
        Assert.Equal(65536, (int?)models["xpersona/vendor/model"]!["context_window"]);
        Assert.Equal(2048, (int?)models["xpersona/vendor/model"]!["max_tokens"]);
        Assert.Equal("language", (string?)models["xiaomimimo/mimo-v2.5-pro"]!["type"]);
        foreach (var id in new[] { "tts", "tts-voicedesign", "tts-voiceclone" })
            Assert.Equal("speech", (string?)models["xiaomimimo/mimo-v2.5-" + id]!["type"]);
        Assert.Equal("transcription", (string?)models["xiaomimimo/mimo-v2.5-asr"]!["type"]);
    }

    [Theory]
    [InlineData("wiserouter", "balanced", Chat, false)]
    [InlineData("wiserouter", "efficient", Messages, true)]
    [InlineData("wiserouter", "powerful", Responses, true)]
    [InlineData("wiserouter", "vendor/model", Vercel, true)]
    [InlineData("xpersona", "vendor/model", Chat, true)]
    [InlineData("xpersona", "vendor/model", Messages, false)]
    [InlineData("xpersona", "vendor/model", Responses, false)]
    [InlineData("xpersona", "vendor/model", Vercel, true)]
    public async Task Compatible_routes_forward_native_metadata_without_overriding_routing(string provider, string model, string path, bool stream)
    {
        var wise = provider == "wiserouter";
        var key = wise ? Wise : Xpersona;
        await using var host = await Start(request =>
        {
            Assert.Equal((wise ? "api.wiserouter.ai" : "www.xpersona.co", Chat), (request.Host, request.Path));
            Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
            Assert.Equal(stream, (bool?)request.Body!["stream"]);
            if (wise && !model.Contains('/'))
            {
                Assert.False(request.Body.AsObject().ContainsKey("model"));
                Assert.Equal(model, (string?)request.Body["router_preference"]);
            }
            else Assert.Equal(model, (string?)request.Body["model"]);
            Assert.Equal("[0,null,false]", request.Body["future_option"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body["providerOptions"]);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync(path, TextBody(path, provider, model, stream), key);
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains("future_response", result);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Vercel, true)]
    public async Task Mimo_prefers_native_text_routes(string path, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.xiaomimimo.com", path == Vercel ? Responses : path), (request.Host, request.Path));
            Assert.Equal("Bearer " + Mimo.Item2, request.Headers["Authorization"]);
            if (path == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal("[0,null,false]", request.Body!["future_option"]!.ToJsonString());
            Assert.Equal("mimo-v2.5-pro", (string?)request.Body["model"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync(path, TextBody(path, "xiaomimimo", "mimo-v2.5-pro", stream), Mimo);
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Mimo_buffered_voice_design_keeps_nested_native_options_and_returns_inline_audio()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal("mimo-v2.5-tts-voicedesign", (string?)request.Body!["model"]);
            Assert.Equal("warm voice", (string?)request.Body["messages"]![0]!["content"]);
            Assert.Equal("assistant", (string?)request.Body["messages"]![1]!["role"]);
            Assert.Equal("test", (string?)request.Body["messages"]![1]!["content"]);
            var audio = request.Body["audio"]!;
            Assert.Equal("wav", (string?)audio["format"]);
            Assert.Equal("[null,7]", audio["future_audio"]!.ToJsonString());
            Assert.True((bool?)audio["optimize_text_preview"]);
            Assert.Null(audio["voice"]);
            var result = FixtureHost.Json("""{"choices":[{"message":{"audio":{"data":"AQID","vendor_audio":true}}}],"future_response":true} """);
            result.Headers.Add("x-request-id", "mimo-request");
            return result;
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"xiaomimimo/mimo-v2.5-tts-voicedesign","text":"test","providerOptions":{"xiaomimimo":{
                "voiceDescription":"warm voice","audio":{"optimize_text_preview":true,"future_audio":[null,7]},"messages":[],"model":"wrong"}}}
            """, Mimo);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        var native = result["providerMetadata"]!["xiaomimimo"]!;
        Assert.True((bool?)native["response"]!["future_response"]);
        Assert.Equal("mimo-request", (string?)native["headers"]!.AsObject()
            .Single(header => string.Equals(header.Key, "x-request-id", StringComparison.OrdinalIgnoreCase)).Value);
    }

    [Fact]
    public async Task Mimo_streaming_voice_clone_projects_audio_and_reported_usage()
    {
        await using var host = await Start(request =>
        {
            Assert.True(request.Stream);
            Assert.Equal(Chat, request.Path);
            Assert.Equal("mimo-v2.5-tts-voiceclone", (string?)request.Body!["model"]);
            Assert.Equal("data:audio/wav;base64,AQID", (string?)request.Body["audio"]!["voice"]);
            Assert.Equal("pcm", (string?)request.Body["audio"]!["format"]);
            return FixtureHost.Sse("""{"choices":[{"delta":{"audio":{"data":"BAUG"}}}]}""",
                """{"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":5,"total_tokens":9}}""", "[DONE]");
        });
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"xiaomimimo/mimo-v2.5-tts-voiceclone","input":"test","stream_format":"sse",
             "providerOptions":{"xiaomimimo":{"audio":{"format":"pcm","voice":"data:audio/wav;base64,AQID"}}}}
            """, Mimo);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("BAUG", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.Contains("\"total_tokens\":9", wire);
    }

    [Fact]
    public async Task Mimo_native_speech_chat_preserves_the_assistant_script_and_native_audio()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal("user", (string?)request.Body!["messages"]![0]!["role"]);
            Assert.Equal("assistant", (string?)request.Body["messages"]![1]!["role"]);
            Assert.Equal("test", (string?)request.Body["messages"]![1]!["content"]);
            Assert.Equal("[0,false]", request.Body["audio"]!["extra"]!.ToJsonString());
            return FixtureHost.Json("""
                {"id":"synthesis","object":"chat.completion","created":1,"choices":[{"index":0,"message":{"role":"assistant","audio":{"id":"audio","data":"AQID"}},"finish_reason":"stop"}]}
                """);
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"xiaomimimo/mimo-v2.5-tts","messages":[{"role":"user","content":"warm voice"},{"role":"assistant","content":"test"}],
             "audio":{"format":"wav","voice":"mimo_default","extra":[0,false]}}
            """, Mimo);
        Assert.Contains("AQID", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Vercel)]
    public async Task Mimo_audio_chat_streams_each_transcription_delta(string path)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.True(request.Stream);
            Assert.Equal("zh", (string?)request.Body!["asr_options"]!["language"]);
            return FixtureHost.Sse("""{"choices":[{"delta":{"content":"first "}}]}""",
                """{"choices":[{"delta":{"content":"second"}}],"vendor_tail":true}""", "[DONE]");
        });
        var body = path == Chat ? """
            {"model":"xiaomimimo/mimo-v2.5-asr","stream":true,"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"AQID","format":"wav"}}]}],
             "xiaomimimo":{"asr_options":{"language":"zh"}}}
            """ : """
            {"model":"xiaomimimo/mimo-v2.5-asr","messages":[{"id":"latest","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],
             "providerMetadata":{"xiaomimimo":{"asr_options":{"language":"zh"}}}}
            """;
        using var response = await host.PostAsync(path, body, Mimo);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"first \"", wire);
        Assert.Contains("\"second\"", wire);
        Assert.Contains("vendor_tail", wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mimo_transcription_accepts_openai_multipart_and_streams_native_deltas(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal(stream, request.Stream);
            var input = request.Body!["messages"]![0]!["content"]![0]!["input_audio"]!;
            Assert.Equal("data:audio/mpeg;base64,AQID", (string?)input["data"]);
            Assert.Equal("mp3", (string?)input["format"]);
            Assert.Equal("en", (string?)request.Body["asr_options"]!["language"]);
            Assert.Equal("[null,false]", request.Body["asr_options"]!["future"]!.ToJsonString());
            return stream ? FixtureHost.Sse("""{"choices":[{"delta":{"content":"Hel"}}]}""",
                """{"choices":[{"delta":{"content":"lo"}}]}""", "[DONE]")
                : FixtureHost.Json("""{"choices":[{"message":{"content":"Hello"}}],"usage":{"seconds":1.5}}""");
        });
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        form.Add(file, "file", "sample.mp3");
        form.Add(new StringContent("xiaomimimo/mimo-v2.5-asr"), "model");
        form.Add(new StringContent("en"), "language");
        form.Add(new StringContent("""{"future":[null,false]}"""), "asr_options");
        form.Add(new StringContent(stream ? "true" : "false"), "stream");
        if (!stream) form.Add(new StringContent("verbose_json"), "response_format");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Mimo);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"text\":\"Hello\"", wire);
        if (stream)
        {
            Assert.Contains("\"delta\":\"Hel\"", wire);
            Assert.Contains("\"delta\":\"lo\"", wire);
            Assert.Contains("transcript.text.done", wire);
        }
        else Assert.Contains("\"duration\":1.5", wire);
    }

    [Fact]
    public async Task Mimo_streaming_transcription_emits_sanitized_raw_events_on_vercel_route()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("zh", (string?)request.Body!["asr_options"]!["language"]);
            Assert.Equal("data:audio/wav;base64,AQID", (string?)request.Body["messages"]![0]!["content"]![0]!["input_audio"]!["data"]);
            return FixtureHost.Sse("""{"choices":[{"delta":{"content":"hello"}}],"future_response":true,"api_key":"fixture-mimo"}""", "[DONE]");
        });
        using var response = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"xiaomimimo/mimo-v2.5-asr","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,
             "providerOptions":{"xiaomimimo":{"asr_options":{"language":"zh"}}}}
            """, Mimo);
        var result = await GatewayTests.Success(response);
        Assert.Contains("\"type\":\"raw\"", result);
        Assert.Contains("future_response", result);
        Assert.DoesNotContain(Mimo.Item2, result);
        Assert.Contains("\"type\":\"finish\"", result);
    }

    [Fact]
    public async Task Mimo_rejects_invalid_clone_samples_without_calling_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("An invalid sample must not reach MiMo."));
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"xiaomimimo/mimo-v2.5-tts-voiceclone","input":"test","voice":"not base64!"}
            """, Mimo);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static string TextBody(string path, string provider, string model, bool stream)
    {
        var json = path switch
        {
            Responses => """{"input":"test"}""",
            Vercel => """{"messages":[{"id":"latest","role":"user","parts":[{"type":"text","text":"test"}]}]}""",
            _ => """{"max_tokens":100,"messages":[{"role":"user","content":"test"}]}"""
        };
        var body = JsonNode.Parse(json)!.AsObject();
        body["model"] = provider + "/" + model;
        if (path != Vercel) body["stream"] = stream;
        body[path == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject
        {
            [provider] = JsonNode.Parse("""{"model":"wrong","authorization":"wrong","stream":false,"future_option":[0,null,false],"router_preference":"wrong"}""")
        };
        return body.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddWiseRouter().AddXpersona().AddXiaomiMIMO(),
            additionalHttpClients: ["wiserouter", "xpersona", "xiaomimimo"]);
}
