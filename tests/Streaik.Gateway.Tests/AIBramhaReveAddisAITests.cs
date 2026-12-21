using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AIBramhaReveAddisAITests
{
    private static readonly (string, string) Bramha = ("x-aibramha-key", "bramha-fixture");
    private static readonly (string, string) Reve = ("x-reve-key", "reve-fixture");
    private static readonly (string, string) Addis = ("x-addisai-key", "addis-fixture");

    [Fact]
    public async Task Models_use_configured_credentials_and_preserve_native_ids()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var anonymous = await host.GetAsync("/v1/models");
        var noKey = await GatewayTests.Success(anonymous);
        Assert.DoesNotContain("aibramha/", noKey);
        Assert.DoesNotContain("reve/", noKey);
        Assert.DoesNotContain("addisai/", noKey);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Bramha, Reve, Addis);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => model!["id"]!.GetValue<string>());
        Assert.Equal(8192, models["aibramha/vendor/Model"]!["context_window"]!.GetValue<int>());
        Assert.Equal("Vendor", models["aibramha/vendor/Model"]!["owned_by"]!.GetValue<string>());
        Assert.Contains("reve/latest", models.Keys);
        Assert.Contains("reve/reve-v2-create@260601", models.Keys);
        Assert.Contains("addisai/addis-1-alef", models.Keys);
        foreach (var language in new[] { "am", "om", "ti", "sw", "ha", "sid", "wal", "en", "fr" })
        {
            Assert.Contains("realtime", models[$"addisai/stt/{language}"]!["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
            if (language is not ("en" or "fr"))
                Assert.Contains("realtime", models[$"addisai/tts/{language}"]!["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        }
        Assert.DoesNotContain("addisai/tts/en", models.Keys);
        Assert.DoesNotContain("addisai/tts/fr", models.Keys);
        string[] expectedTranslations =
        [
            "addisai/translate/am/en", "addisai/translate/am/om", "addisai/translate/am/ti",
            "addisai/translate/en/am", "addisai/translate/en/om", "addisai/translate/en/ti",
            "addisai/translate/om/am", "addisai/translate/om/en", "addisai/translate/om/ti",
            "addisai/translate/ti/am", "addisai/translate/ti/en", "addisai/translate/ti/om"
        ];
        var translationIds = models.Keys.Where(id => id.StartsWith("addisai/translate/", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        Assert.Equal(expectedTranslations, translationIds);
        var request = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/models", request.Path);
        Assert.Equal("Bearer bramha-fixture", request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("aibramha", "chat/completions", false)]
    [InlineData("aibramha", "chat/completions", true)]
    [InlineData("aibramha", "responses", false)]
    [InlineData("aibramha", "messages", true)]
    [InlineData("aibramha", "vercel", true)]
    [InlineData("addisai", "chat/completions", false)]
    [InlineData("addisai", "responses", true)]
    [InlineData("addisai", "messages", false)]
    [InlineData("addisai", "vercel", true)]
    public async Task Chat_protocols_forward_native_options_and_return_raw_metadata(string provider, string protocol, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        var model = provider == "aibramha" ? "vendor/Model" : "addis-1-alef";
        var options = JsonNode.Parse("""{"trace":{"values":[1,true]},"model":"wrong","headers":{"Authorization":"bad"}}""")!;
        if (provider == "addisai") options["generation_config"] = JsonNode.Parse("""{"stream":true,"future":{"nested":null}}""");
        var request = new JsonObject { ["model"] = $"{provider}/{model}" };
        if (protocol == "vercel")
        {
            request["providerMetadata"] = new JsonObject { [provider] = options };
            request["messages"] = JsonNode.Parse("""[{"id":"u1","role":"user","parts":[{"type":"text","text":"hi"}]}]""");
        }
        else
        {
            request[provider] = options;
            request["stream"] = stream;
            if (protocol == "responses") request["input"] = "hi";
            else request["messages"] = JsonNode.Parse("""[{"role":"user","content":"hi"}]""");
            if (protocol == "messages") request["max_tokens"] = 64;
        }
        using var response = await host.PostAsync(protocol == "vercel" ? "/api/chat" : $"/v1/{protocol}", request.ToJsonString(),
            provider == "addisai" ? Addis : Bramha);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var native = Assert.Single(host.Requests);
        Assert.True(native.Body!["trace"]!["values"]![1]!.GetValue<bool>());
        Assert.Null(native.Body["headers"]);
        if (provider == "aibramha")
        {
            Assert.Equal("/api/v1/chat/completions", native.Path);
            Assert.Equal("www.aibramha.in", native.Host);
            Assert.Equal("Bearer bramha-fixture", native.Headers["Authorization"]);
            Assert.Equal(model, native.Body["model"]!.GetValue<string>());
            Assert.Equal(stream, native.Stream);
        }
        else
        {
            Assert.Equal("/api/v1/chat_generate", native.Path);
            Assert.Equal("api.addisassistant.com", native.Host);
            Assert.Equal("addis-fixture", native.Headers["x-api-key"]);
            Assert.Equal("hi", native.Body["prompt"]!.GetValue<string>());
            Assert.Equal("am", native.Body["target_language"]!.GetValue<string>());
            Assert.Equal(stream, native.Body["generation_config"]!["stream"]!.GetValue<bool>());
            Assert.True(native.Body["generation_config"]!["future"]!.AsObject().ContainsKey("nested"));
        }
    }

    [Fact]
    public async Task Reve_generation_preserves_raw_postprocessing_and_credits()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/api/images", """
            {"model":"reve/latest","prompt":"draw","aspectRatio":"3:2","n":2,"seed":8,
             "providerOptions":{"reve":{"version":"wrong","stream":true,"extension":{"a":[null,1]},
             "postprocessing":[{"process":"upscale","upscale_factor":2,"future":{"keep":true}}]}}}
            """, Reve);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Contains("aGVsbG8=", json["images"]![0]!.GetValue<string>());
        Assert.Equal(3, json["providerMetadata"]!["reve"]!["credits_used"]!.GetValue<int>());
        Assert.Equal(0.0039999999999999m, json["providerMetadata"]!["gateway"]!["cost"]!.GetValue<decimal>());
        Assert.True(json["providerMetadata"]!["reve"]!["native"]!["nested"]![1]!.GetValue<bool>());
        Assert.Null(json["providerMetadata"]!["reve"]!["image"]);
        Assert.Equal(2, json["warnings"]!.AsArray().Count);
        var native = Assert.Single(host.Requests);
        Assert.Equal("/v2/image/create", native.Path);
        Assert.Equal("reve-fixture", native.Headers["x-api-key"]);
        Assert.Equal("reve-v2-create@260601", native.Body!["version"]!.GetValue<string>());
        Assert.Equal("3:2", native.Body["aspect_ratio"]!.GetValue<string>());
        Assert.True(native.Body["postprocessing"]![0]!["future"]!["keep"]!.GetValue<bool>());
        Assert.True(native.Body["extension"]!["a"]!.AsArray()[0] is null);
        Assert.Null(native.Body["stream"]);
    }

    [Fact]
    public async Task Reve_edit_accepts_inline_and_remote_references_and_emits_one_completion()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"reve/reve-v2-create@20260601","prompt":"edit","stream":true,
             "images":[{"image_url":"data:image/png;base64,YQ=="},{"image_url":"https://example.invalid/reference.png"}],
             "reve":{"references":[{"data":"wrong"}],"native":{"keep":true}}}
            """, Reve);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("event: image_edit.completed", wire);
        Assert.Contains("credits_used", wire);
        Assert.DoesNotContain("partial_image", wire);
        var native = Assert.Single(host.Requests);
        Assert.Equal("reve-v2-create@260601", native.Body!["version"]!.GetValue<string>());
        Assert.Equal(new[] { "YQ==", "https://example.invalid/reference.png" },
            native.Body["references"]!.AsArray().Select(reference => reference!["data"]!.GetValue<string>()));
        Assert.True(native.Body["native"]!["keep"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Reve_edit_maps_multipart_uploads_to_native_references()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("reve/latest"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }, "image", "input.png");
        using var response = await host.PostFormAsync("/v1/images/edits", form, Reve);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("aGVsbG8=", json["data"]![0]!["b64_json"]!.GetValue<string>());
        Assert.Equal("AQID", Assert.Single(host.Requests).Body!["references"]![0]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task AddisAI_translation_uses_model_pair_and_preserves_each_raw_result_in_order()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"addisai/translate/en/om","input":[{"role":"user","content":"one"},{"role":"assistant","content":"skip"},
             {"role":"user","content":"two"}],"addisai":{"target_language":"bad","extension":{"values":[1,true]}}}
            """, Addis);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("translated one\ntranslated two", json["output"]![0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("one", json["metadata"]!["addisai"]!["responses"]![0]!["raw_text"]!.GetValue<string>());
        Assert.Equal("two", json["metadata"]!["addisai"]!["responses"]![1]!["raw_text"]!.GetValue<string>());
        Assert.Equal(new[] { "one", "two" }, host.Requests.Select(request => request.Body!["text"]!.GetValue<string>()));
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("/api/v1/translate", request.Path);
            Assert.Equal("en", request.Body!["source_language"]!.GetValue<string>());
            Assert.Equal("om", request.Body["target_language"]!.GetValue<string>());
            Assert.True(request.Body["extension"]!["values"]![1]!.GetValue<bool>());
        });
    }

    [Fact]
    public async Task AddisAI_speech_downloads_the_clip_without_credentials_and_streams_MP3_frames()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"addisai/tts/am","text":"hi","outputFormat":"mp3",
             "providerOptions":{"addisai":{"language":"om","stream":true,"client_request_id":"my-voice","opaque":{"value":null}}}}
            """, Addis);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("mp3", json["audio"]!["format"]!.GetValue<string>());
        Assert.Equal("aGVsbG8=", json["audio"]!["base64"]!.GetValue<string>());
        Assert.Equal("clip_fixture", json["providerMetadata"]!["addisai"]!["response"]!["data"]!["id"]!.GetValue<string>());
        Assert.Equal("ETB", json["providerMetadata"]!["addisai"]!["usage"]!["currency"]!.GetValue<string>());
        using var stream = await host.PostAsync("/v1/audio/speech", """
            {"model":"addisai/tts/om","input":"hi","voice":"om-bikila","stream_format":"sse"}
            """, Addis);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.Contains("aGVsbG8=", wire);
        var requests = host.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal("/api/v1/voice/generations", requests[0].Path);
        Assert.Equal("am", requests[0].Body!["language"]!.GetValue<string>());
        Assert.True(requests[0].Body!["opaque"]!.AsObject().ContainsKey("value"));
        Assert.Equal("my-voice", requests[0].Body!["client_request_id"]!.GetValue<string>());
        Assert.Equal("/fixture-clip", requests[1].Path);
        Assert.DoesNotContain("x-api-key", requests[1].Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("/api/v1/voice/generations/stream", requests[2].Path);
        Assert.Equal("om", requests[2].Body!["language"]!.GetValue<string>());
        Assert.Equal("om-bikila", requests[2].Body!["voice_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task AddisAI_transcription_posts_audio_and_keeps_native_metadata_on_Vercel()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"addisai/stt/om","audio":"aGVsbG8=","mediaType":"audio/wav",
             "providerOptions":{"addisai":{"language_code":"am","future":{"values":[null,1]}}}}
            """, Addis);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("heard", json["text"]!.GetValue<string>());
        Assert.Equal("om", json["language"]!.GetValue<string>());
        Assert.True(json["providerMetadata"]!["addisai"]!["usage"]!["settled"]!.GetValue<bool>());
        Assert.True(json["providerMetadata"]!["addisai"]!["response"]!["data"]!["extra"]!.GetValue<bool>());
        var native = Assert.Single(host.Requests);
        Assert.StartsWith("/api/v1/scribe/transcribe?", native.Path);
        Assert.Equal("addis-fixture", native.Headers["x-api-key"]);
        Assert.Contains("name=audio;", native.RawBody);
        Assert.Contains("hello", native.RawBody);
        Assert.DoesNotContain("name=request_data", native.RawBody);
        Assert.Contains("language=om", native.Path);
        Assert.Contains("future=", native.Path);
    }

    [Fact]
    public async Task AddisAI_OpenAI_transcription_forwards_native_Scribe_stream()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("addisai/stt/am"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "input.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Addis);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("heard", wire);
        Assert.Contains("providerMetadata", wire);
        Assert.Contains("stream=true", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task AddisAI_transcription_model_routes_Responses_audio_to_the_STT_endpoint()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"addisai/stt/am","input":[{"role":"user","content":[
             {"type":"input_file","filename":"audio.wav","file_data":"data:audio/wav;base64,aGVsbG8="}]}],
             "addisai":{"future":{"enabled":true}}}
            """, Addis);
        var json = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("heard", json["output"]![0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.True(json["metadata"]!["addisai"]!["usage"]!["settled"]!.GetValue<bool>());
        var request = Assert.Single(host.Requests);
        Assert.StartsWith("/api/v1/scribe/transcribe?", request.Path);
        Assert.Contains("future=", request.Path);
    }

    [Theory]
    [InlineData("tts/wal", "/api/v1/realtime/sessions", "/api/v1/realtime/voice", "wal")]
    [InlineData("stt/fr", "/api/v1/scribe/sessions", "/api/v1/scribe/stream", "fr")]
    public async Task AddisAI_ticket_uses_scoped_provider_session_and_is_not_cacheable(string model, string endpoint, string socket, string language)
    {
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Json(new JsonObject { ["data"] = new JsonObject
        {
            ["token"] = "one-use-fixture", ["websocket_url"] = "wss://api.addisassistant.com" + socket,
            ["expires_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60
        } }.ToJsonString()), aiBramhaReveAddisAI: true);
        using var result = await host.PostAsync($"/api/realtime/token/addisai/{model}", "{}", Addis);
        var wire = JsonNode.Parse(await GatewayTests.Success(result))!;
        Assert.Equal("one-use-fixture", wire["token"]!.GetValue<string>());
        Assert.Equal("wss://api.addisassistant.com" + socket, wire["url"]!.GetValue<string>());
        Assert.True(result.Headers.CacheControl!.NoStore);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(endpoint, upstream.Path);
        Assert.Equal(language, upstream.Body!["language"]!.GetValue<string>());
        Assert.Equal("addis-fixture", upstream.Headers["x-api-key"]);
    }

    [Fact]
    public async Task AddisAI_clip_recovery_never_starts_another_generation()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        using var result = await host.PostAsync("/api/speech", """
            {"model":"addisai/tts/am","text":"recover","providerOptions":{"addisai":{"clip_id":"clip_fixture","client_request_id":"my-voice"}}}
            """, Addis);
        var wire = JsonNode.Parse(await GatewayTests.Success(result))!;
        Assert.Equal("aGVsbG8=", wire["audio"]!["base64"]!.GetValue<string>());
        Assert.Equal(new[] { "/api/v1/voice/clips/clip_fixture", "/fixture-clip" }, host.Requests.Select(r => r.Path));
        Assert.All(host.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Fact]
    public async Task AddisAI_chat_streams_native_deltas_and_keeps_system_and_persona_separate()
    {
        await using var host = await FixtureHost.StartAsync(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"text\":\"one\"}\n\ndata: {\"text\":\" two\",\"finish_reason\":\"stop\",\"usage_metadata\":{\"total_token_count\":5}}\n\ndata: [DONE]\n\n",
                System.Text.Encoding.UTF8, "text/event-stream")
        }, aiBramhaReveAddisAI: true);
        using var result = await host.PostAsync("/v1/chat/completions", """
            {"model":"addisai/addis-1-alef","stream":true,"stream_options":{"include_usage":true},
             "messages":[{"role":"system","content":"Concise"},{"role":"user","content":"Start"}],
             "addisai":{"target_language":"ti","persona":"Local guide"}}
            """, Addis);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("\"content\":\"one\"", wire);
        Assert.Contains("\"content\":\" two\"", wire);
        Assert.Contains("\"total_tokens\":5", wire);
        var request = Assert.Single(host.Requests).Body!;
        Assert.Equal("ti", request["target_language"]!.GetValue<string>());
        Assert.Equal("Concise", request["system"]!.GetValue<string>());
        Assert.Equal("Local guide", request["persona"]!.GetValue<string>());
        Assert.True(request["generation_config"]!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AddisAI_chat_sends_native_multipart_and_preserves_returned_file_references()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"data":{"response_text":"image", "uploaded_attachments":[{"fileUri":"addis://files/test","mimeType":"image/png"}]}}
            """), aiBramhaReveAddisAI: true);
        using var result = await host.PostAsync("/v1/chat/completions", """
            {"model":"addisai/addis-1-alef","messages":[{"role":"user","content":[{"type":"text","text":"Describe"},
              {"type":"image_url","image_url":{"url":"data:image/png;base64,aGVsbG8="}}]}]}
            """, Addis);
        Assert.Contains("addis://files/test", await GatewayTests.Success(result));
        var native = Assert.Single(host.Requests);
        Assert.StartsWith("multipart/form-data", native.ContentType);
        Assert.Contains("name=attachment_0", native.RawBody);
        Assert.Contains("name=request_data", native.RawBody);
        Assert.Contains("\"attachment_field_names\":[\"attachment_0\"]", native.RawBody);
    }

    [Fact]
    public async Task AddisAI_chat_passes_function_definitions_and_preserves_opaque_tool_state()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"data":{"finish_reason":"tool_calls","tool_calls":[{"id":"call_1","type":"function",
              "function":{"name":"lookup","arguments":"{}"},"addis_tool_state":"fixture-opaque-state"}]}}
            """), aiBramhaReveAddisAI: true);
        using var result = await host.PostAsync("/v1/chat/completions", """
            {"model":"addisai/addis-1-alef","messages":[{"role":"user","content":"Look up the weather"}],
              "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}],"tool_choice":"auto"}
            """, Addis);
        var wire = JsonNode.Parse(await GatewayTests.Success(result))!;
        Assert.Equal("tool_calls", wire["choices"]![0]!["finish_reason"]!.GetValue<string>());
        Assert.Equal("fixture-opaque-state", wire["choices"]![0]!["message"]!["tool_calls"]![0]!["addis_tool_state"]!.GetValue<string>());
        var native = Assert.Single(host.Requests).Body!;
        Assert.Equal("lookup", native["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        Assert.Equal("auto", native["tool_choice"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/api/chat")]
    public async Task AddisAI_keeps_the_complete_native_tool_call_even_when_the_client_protocol_projects_it(string path)
    {
        const string args = "{ \"amount\": 1.00 }";
        var tool = new JsonObject { ["id"] = "call_fixture", ["type"] = "function", ["addis_tool_state"] = "opaque-state.+/=-_",
            ["function"] = new JsonObject { ["name"] = "lookup", ["arguments"] = args }, ["future"] = JsonNode.Parse("""{"nested":[null,true]}""") };
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(new JsonObject { ["data"] = new JsonObject
        {
            ["finish_reason"] = "tool_calls", ["tool_calls"] = new JsonArray(tool.DeepClone())
        } }.ToJsonString()), aiBramhaReveAddisAI: true);
        var body = new JsonObject { ["model"] = "addisai/addis-1-alef", ["messages"] = path == "/api/chat" ?
            JsonNode.Parse("""[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]""") :
            JsonNode.Parse("""[{"role":"user","content":"hi"}]""") };
        if (path == "/api/chat") body["providerMetadata"] = JsonNode.Parse("""
            {"addisai":{"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}}
            """);
        using var result = await host.PostAsync(path, body.ToJsonString(), Addis);
        var wire = await GatewayTests.Success(result);
        if (path == "/v1/chat/completions")
        {
            var raw = JsonNode.Parse(wire)!;
            Assert.True(JsonNode.DeepEquals(tool, raw["choices"]?[0]?["message"]?["tool_calls"]?[0]));
            Assert.True(JsonNode.DeepEquals(tool, raw["providerMetadata"]?["addisai"]?["data"]?["tool_calls"]?[0]));
        }
        else
        {
            var frames = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
                .Select(line => JsonNode.Parse(line[6..])!).ToArray();
            Assert.Contains(frames, frame => frame["messageMetadata"] is JsonObject md && md.ToJsonString().Contains("opaque-state", StringComparison.Ordinal)
                && md.ToJsonString().Contains("nested", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AddisAI_requires_explicit_native_history_for_tool_continuation_and_passes_it_unchanged()
    {
        await using var host = await FixtureHost.StartAsync(Reply, aiBramhaReveAddisAI: true);
        var body = JsonNode.Parse("""
            {"model":"addisai/addis-1-alef","messages":[{"role":"user","content":"lookup"},
              {"role":"assistant","tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"},"addis_tool_state":"opaque"}]},
              {"role":"tool","tool_call_id":"call_1","content":"result"}]}
            """)!;
        using var refused = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Addis);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Empty(host.Requests);

        // This fixture only tests passthrough. It does not assert an upstream tool result schema.
        var native = JsonNode.Parse("""[{"role":"assistant","unknown_provider_field":{"state":"opaque","nested":[null,true]}}]""")!;
        body["addisai"] = new JsonObject { ["conversation_history"] = native.DeepClone() };
        using var supplied = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Addis);
        await GatewayTests.Success(supplied);
        Assert.True(JsonNode.DeepEquals(native, Assert.Single(host.Requests).Body!["conversation_history"]));
    }

    [Fact]
    public async Task Invalid_native_options_do_not_send_requests_and_bad_upstream_results_fail()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"no_image":true}"""), aiBramhaReveAddisAI: true);
        using var invalid = await host.PostAsync("/v1/images/generations", """
            {"model":"reve/latest","prompt":"draw","reve":{"postprocessing":"wrong"}}
            """, Reve);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidPair = await host.PostAsync("/v1/chat/completions", """
            {"model":"addisai/translate/en/en","messages":[{"role":"user","content":"hi"}]}
            """, Addis);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidPair.StatusCode);
        Assert.Empty(host.Requests);
        using var malformed = await host.PostAsync("/v1/images/generations", """
            {"model":"reve/latest","prompt":"draw"}
            """, Reve);
        Assert.Equal(HttpStatusCode.BadGateway, malformed.StatusCode);
    }

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/api/v1/models" => FixtureHost.Json("""
            {"models":[{"id":"vendor/Model","name":"Fixture","description":"native description","category":"language",
              "provider":"Vendor","context_length":8192}]}
            """),
        "/api/v1/chat/completions" => FixtureHost.Reply(request with { Path = "/v1/chat/completions" }),
        "/api/v1/chat_generate" => FixtureHost.Json("""
            {"response_text":"hello","modelVersion":"test","usage_metadata":{"prompt_token_count":1,"candidates_token_count":2,
             "total_token_count":3},"future_response":{"flags":[true,null]}}
            """),
        "/v2/image/create" => FixtureHost.Json("""{"image":"aGVsbG8=","credits_used":3,"native":{"nested":[null,true]}}"""),
        "/api/v1/translate" => FixtureHost.Json(new JsonObject
        {
            ["data"] = new JsonObject { ["translation"] = $"translated {request.Body!["text"]!.GetValue<string>()}" },
            ["raw_text"] = request.Body!["text"]!.DeepClone()
        }.ToJsonString()),
        "/api/v1/voice/generations" => FixtureHost.Json(VoiceClip),
        "/api/v1/voice/clips/clip_fixture" => FixtureHost.Json(VoiceClip),
        "/api/v1/voice/generations/stream" => VoiceFrames(),
        "/fixture-clip" => new(HttpStatusCode.OK) { Content = new ByteArrayContent("hello"u8.ToArray()) { Headers = { ContentType = new("audio/mpeg") } } },
        var path when path.StartsWith("/api/v1/scribe/transcribe?", StringComparison.Ordinal) => path.Contains("stream=true", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new StringContent("{\"type\":\"transcript.partial\",\"text\":\"heard\"}\n" + ScribeResult, System.Text.Encoding.UTF8, "application/x-ndjson") }
            : FixtureHost.Json(ScribeResult),
        _ => FixtureHost.Reply(request)
    };

    private const string VoiceClip = """{"data":{"id":"clip_fixture","audio_url":"https://assets.example.com/fixture-clip","usage":{"currency":"ETB","credits_used":0.1}}}""";
    private const string ScribeResult = """{"type":"transcript.completed","data":{"text":"heard","seconds":1,"extra":true,"usage":{"settled":true,"currency":"ETB","credits_used":0.01}}}""";

    private static HttpResponseMessage VoiceFrames()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([0, 0, 0, 5, .. "hello"u8, 0, 0, 0, 0, .. System.Text.Encoding.UTF8.GetBytes(VoiceClip)])
                { Headers = { ContentType = new("application/octet-stream") } }
        };
        response.Headers.Add("x-addis-audio-protocol", "mp3-frames-v1");
        return response;
    }
}
