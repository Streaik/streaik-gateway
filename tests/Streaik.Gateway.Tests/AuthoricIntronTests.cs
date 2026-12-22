using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AuthoricIntronTests
{
    private static readonly (string, string) Authoric = ("X-Authoric-Key", "au_agent_fixture");
    private static readonly (string, string) App = ("X-Authoric-AppUid", "app_fixture");
    private static readonly (string, string) Intron = ("X-Intron-Key", "intron-fixture-key");

    [Fact]
    public async Task Discovery_requires_Authoric_AppUid_and_exposes_documented_Intron_languages_and_voices()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Static discovery must not call upstream."));
        using var missing = await host.PostAsync("/v1/responses", """{"model":"authoric/agent","input":"test"}""", Authoric);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var response = await host.GetAsync("/v1/models", Authoric, App, Intron);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "authoric/agent" && (string?)m?["tags"]?[0] == "agent");
        Assert.Contains(models, m => (string?)m?["id"] == "intron/stt/rw" && (string?)m?["type"] == "transcription"
            && ((string?)m?["name"])!.Contains("Kinyarwanda-English-French"));
        Assert.Contains(models, m => (string?)m?["id"] == "intron/tts/voice/en/igala/female" && (string?)m?["tags"]?[0] == "voice");
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "intron/tts/voice/en/igala/male");
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("pending_approval")]
    [InlineData("budget_paused")]
    public async Task Authoric_preserves_both_action_shapes_and_polls_a_protected_run_without_a_session(string halted)
    {
        var released = false;
        await using var host = await Start(request =>
        {
            Assert.Equal("api.authoric.ai", request.Host);
            Assert.Equal("Bearer " + Authoric.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(App.Item1));
            if (request.Path == "/app_fixture/agent/invoke")
            {
                Assert.Equal("POST", request.Method);
                Assert.Equal("first-turn", request.Headers["Idempotency-Key"]);
                Assert.Equal("test", (string?)request.Body!["message"]);
                Assert.Null(request.Body["agent"]);
                return FixtureHost.Json("""{"ok":true,"status":"running","runUid":"run1","actions":{"poll":{"method":"GET","href":"https://unrelated.example/run"}}}""", HttpStatusCode.Accepted);
            }
            Assert.Equal("/app_fixture/agent/runs/run1", request.Path);
            Assert.Equal("GET", request.Method);
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            return released
                ? FixtureHost.Json("""{"runUid":"run1","status":"done","sessionUid":"session1","message":"returned answer"}""")
                : FixtureHost.Json($$"""{"runUid":"run1","status":"{{halted}}","steps":[{"type":"review"}],"actions":{"poll":"/app_fixture/agent/runs/run1","dashboard":"https://console.example.com/inbox"} }""");
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"authoric/agent","input":"test"}""", Authoric, App, ("Idempotency-Key", "first-turn"));
        var result = await Body(first);
        Assert.Equal("incomplete", (string?)result["status"]);
        var metadata = result["providerMetadata"]!["authoric"]!;
        Assert.Equal(halted, (string?)metadata["status"]);
        Assert.Equal("run1", (string?)metadata["runUid"]);
        Assert.Null(metadata["sessionUid"]);
        Assert.IsType<JsonObject>(metadata["admission"]!["actions"]);
        Assert.Equal("/app_fixture/agent/runs/run1", (string?)metadata["raw"]?["actions"]?["poll"]);
        var receipt = result["output"]!.AsArray().Last(o => (string?)o?["name"] == "authoric_session")!;
        var replay = new JsonObject { ["model"] = "authoric/agent", ["input"] = new JsonArray(receipt.DeepClone()) }.ToJsonString();
        using var wrongApp = await host.PostAsync("/v1/responses", replay, Authoric, (App.Item1, "other_app"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongApp.StatusCode);
        released = true;
        using var next = await host.PostAsync("/v1/responses", replay, Authoric, App);
        var final = await Body(next);
        Assert.Equal("completed", (string?)final["status"]);
        Assert.Equal("session1", (string?)final["providerMetadata"]?["authoric"]?["sessionUid"]);
        Assert.Contains("returned answer", final.ToJsonString());
        Assert.Equal(new[] { "POST", "GET", "GET" }, host.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Authoric_stops_a_run_only_with_explicit_existing_session_control()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/app_fixture/agent/invoke" => FixtureHost.Json("""{"runUid":"run1","status":"pending_approval"}""", HttpStatusCode.Accepted),
            "/app_fixture/agent/runs/run1/abort" when request.Method == "POST" => FixtureHost.Json("""{"runUid":"run1","status":"aborted"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"authoric/agent","input":"test"}""", Authoric, App);
        var result = await Body(first);
        var item = result["output"]!.AsArray().Last(o => (string?)o?["name"] == "authoric_session");
        var output = item!["output"] is JsonValue value ? JsonNode.Parse(value.GetValue<string>()) : item["output"];
        var token = (string)output!["receipt"]!;
        using var stop = await host.PostAsync("/v1/responses", $$"""{"model":"authoric/agent","authoric":{"session_reference":"{{token}}","session_input":{"submission_id":"8ff0bdc4-78e2-496f-9ada-e8398abebf7e","cancel":true} } }""", Authoric, App);
        Assert.True((bool?)((await Body(stop))["accepted"]));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}]")]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]")]
    [InlineData("/v1/messages", "\"max_tokens\":128,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]")]
    public async Task Authoric_uses_the_existing_agent_adapters(string endpoint, string input)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/app_fixture/agent/invoke", request.Path);
            Assert.Equal("hello", (string?)request.Body!["message"]);
            return FixtureHost.Json("""{"ok":true,"runUid":"run1","sessionUid":"session1","status":"completed","message":"authoric answer"}""");
        });
        using var response = await host.PostAsync(endpoint, $$"""{"model":"authoric/agent",{{input}}}""", Authoric, App);
        Assert.Contains("authoric answer", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Intron_polls_timed_out_TTS_then_downloads_OPUS_without_credentials(bool sse)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/ogg") } } };
            }
            Assert.Equal("infer.voice.intron.io", request.Host);
            Assert.Equal("Bearer " + Intron.Item2, request.Headers["Authorization"]);
            if (request.Path == "/tts/v1/generate")
            {
                Assert.Equal("Good morning", (string?)request.Body!["text"]);
                Assert.Equal("en", (string?)request.Body["voice_language"]);
                Assert.Equal("swahili", (string?)request.Body["voice_accent"]);
                Assert.Equal("female", (string?)request.Body["voice_gender"]);
                Assert.Equal("opus", (string?)request.Body["output_audio_format"]);
                Assert.Null(request.Body["model"]);
                return FixtureHost.Json("""{"data":{"text_id":"text1"},"status":"Error"}""", HttpStatusCode.ServiceUnavailable);
            }
            Assert.Equal("/tts/v1/status/text1", request.Path);
            return FixtureHost.Json("""{"data":{"text_id":"text1","processing_status":"TTS_TEXT_AUDIO_GENERATED","audio_duration_in_seconds":3,"audio_path":"https://media.example.com/clip.opus?signature=secret"}}""");
        });
        using var response = sse
            ? await host.PostAsync("/v1/audio/speech", """{"model":"intron/tts/voice/en/swahili/female","input":"Good morning","response_format":"opus","stream_format":"sse"}""", Intron)
            : await host.PostAsync("/api/speech", """{"model":"intron/tts/voice/en/swahili/female","text":"Good morning","outputFormat":"opus"}""", Intron);
        var wire = await GatewayTests.Success(response);
        if (sse)
        {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("speech.audio.done", wire);
            Assert.Contains("AQID", wire);
            Assert.Contains("audio_duration_in_seconds", wire);
        }
        else
        {
            var result = JsonNode.Parse(wire)!;
            Assert.Equal("AQID", (string?)result["audio"]?["base64"]);
            Assert.Equal("opus", (string?)result["audio"]?["format"]);
            Assert.Equal(3, (int?)result["providerMetadata"]?["intron"]?["job"]?["data"]?["audio_duration_in_seconds"]);
        }
        Assert.DoesNotContain("signature=secret", wire);
        Assert.Equal(new[] { "POST", "GET", "GET" }, host.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Intron_polls_timed_out_STT_and_keeps_OpenAI_transcript_shape_and_native_metadata()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("infer.voice.intron.io", request.Host);
            Assert.Equal("Bearer " + Intron.Item2, request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("/file/v1/upload/sync", request.Path);
                Assert.Contains("name=audio_file_blob", request.RawBody);
                Assert.Contains("name=audio_file_name", request.RawBody);
                Assert.Contains("name=use_language_asr_input", request.RawBody);
                Assert.Contains("sw", request.RawBody);
                Assert.Contains("name=get_summary", request.RawBody);
                return FixtureHost.Json("""{"data":{"file_id":"file1"},"status":"Error"}""", HttpStatusCode.ServiceUnavailable);
            }
            Assert.Equal("/file/v1/status/file1", request.Path);
            return FixtureHost.Json("""{"data":{"file_id":"file1","processing_status":"FILE_TRANSCRIBED","audio_transcript":"Habari dunia","processed_audio_duration_in_seconds":8,"future":true}}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("intron/stt/sw"), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("""{"intron":{"get_summary":"TRUE"}}"""), "providerOptions");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Intron);
        var result = await Body(response);
        Assert.Equal("Habari dunia", (string?)result["text"]);
        Assert.Equal("sw", (string?)result["language"]);
        Assert.Equal(8, (int?)result["duration"]);
        Assert.True((bool?)result["providerMetadata"]?["intron"]?["data"]?["future"]);
        Assert.Equal(new[] { "POST", "GET" }, host.Requests.Select(r => r.Method));
    }

    [Theory]
    [InlineData("intron/tts/voice/en/swahili/female", """{"type":"text","text":"Good morning"}""", "synthesize_speech")]
    [InlineData("intron/stt/sw", """{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}""", "transcribe_audio")]
    public async Task Intron_chat_media_uses_provider_executed_MCP_compatible_results(string model, string part, string tool)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/tts/v1/generate" => FixtureHost.Json("""{"data":{"processing_status":"TTS_TEXT_AUDIO_GENERATED","audio_path":"https://media.example.com/clip.wav"}}"""),
            "/clip.wav" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } },
            "/file/v1/upload/sync" => FixtureHost.Json("""{"data":{"processing_status":"FILE_TRANSCRIBED","audio_transcript":"Habari dunia"}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{{part}}]}]}""", Intron);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(tool, wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Contains("\"intron\"", wire);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddAuthoric().AddIntron().AddStreaikReferences(),
            additionalHttpClients: ["authoric", "intron", "intron-assets"], fixtureProviderSettings: false);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
