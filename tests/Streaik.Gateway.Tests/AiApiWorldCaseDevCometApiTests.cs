using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AiApiWorldCaseDevCometApiTests
{
    private static readonly (string, string) AiApiWorld = ("X-AiApiWorld-Key", "test-aiapiworld");
    private static readonly (string, string) CaseDev = ("X-CaseDev-Key", "test-casedev");
    private static readonly (string, string) Comet = ("X-CometAPI-Key", "test-cometapi");
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", WebChat = "/api/chat";

    [Theory]
    [InlineData("aiapiworld", Chat, Chat, false)]
    [InlineData("aiapiworld", Chat, Chat, true)]
    [InlineData("aiapiworld", Responses, Chat, true)]
    [InlineData("aiapiworld", Messages, Chat, false)]
    [InlineData("aiapiworld", WebChat, Chat, true)]
    [InlineData("casedev", Chat, Chat, true)]
    [InlineData("casedev", Responses, Chat, false)]
    [InlineData("casedev", Messages, Chat, true)]
    [InlineData("casedev", WebChat, Chat, true)]
    [InlineData("cometapi", Chat, Chat, true)]
    [InlineData("cometapi", Responses, Responses, false)]
    [InlineData("cometapi", Responses, Responses, true)]
    [InlineData("cometapi", Messages, Messages, false)]
    [InlineData("cometapi", Messages, Messages, true)]
    [InlineData("cometapi", WebChat, Chat, true)]
    public async Task Text_protocols_use_the_correct_transport_and_preserve_native_options(string id, string ingress, string upstream, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(r => FixtureHost.Reply(r with { Path = upstream }), aiApiWorldCaseDevCometApi: true);
        var (key, domain, prefix) = Provider(id);
        var body = JsonNode.Parse(ingress switch
        {
            Responses => """{"input":"find"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"find"}]}""",
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"find"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"find"}]}""",
        })!.AsObject();
        body["model"] = $"{id}/publisher/Model";
        var options = JsonNode.Parse("""{"future_request":{"values":[false,7,null]},"model":"ignored","stream":false}""");
        if (ingress == WebChat) body["providerMetadata"] = new JsonObject { [id] = options };
        else { body[id] = options; body["stream"] = stream; }

        using var response = await host.PostAsync(ingress, body.ToJsonString(), key, ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(prefix + upstream, sent.Path);
        Assert.Equal(domain, sent.Host);
        Assert.Equal($"Bearer {key.Item2}", sent.Headers["Authorization"]);
        Assert.Equal("publisher/Model", (string?)sent.Body!["model"]);
        Assert.Equal("[false,7,null]", sent.Body["future_request"]!["values"]!.ToJsonString());
        Assert.Null(sent.Body[id]);
        Assert.Equal(stream, sent.Stream);
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("aiapiworld")]
    [InlineData("casedev")]
    public async Task Embeddings_use_the_native_endpoint_for_both_wire_contracts(string id)
    {
        await using var host = await FixtureHost.StartAsync(_ =>
        {
            var reply = FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"native_response":{"score":7}}""");
            reply.Headers.Add("x-request-id", "embed-1");
            reply.Headers.Add("Set-Cookie", "private=1");
            return reply;
        }, aiApiWorldCaseDevCometApi: true);
        var (key, domain, prefix) = Provider(id);
        using var sdk = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"{{{{id}}}}/vendor/vector","values":["test"],"providerOptions":{"{{{{id}}}}":{"native":{"flag":false},"input":"ignored"}}}
            """, key);
        var sdkBody = await GatewayTests.Success(sdk);
        Assert.Contains("native_response", sdkBody);
        Assert.Contains("embed-1", sdkBody);
        Assert.DoesNotContain("private=1", sdkBody);

        using var native = await host.PostAsync("/v1/embeddings", $$$$"""
            {"model":"{{{{id}}}}/vendor/vector","input":"test","{{{{id}}}}":{"native":{"flag":false}}}
            """, key);
        Assert.Contains("0.5", await GatewayTests.Success(native));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal(prefix + "/v1/embeddings", r.Path);
            Assert.Equal(domain, r.Host);
            Assert.Equal("vendor/vector", (string?)r.Body!["model"]);
            Assert.Equal(false, (bool?)r.Body["native"]!["flag"]);
            Assert.DoesNotContain("ignored", r.Body["input"]!.ToJsonString());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Models_support_native_catalog_shapes_and_case_dev_voice_expansion(bool bareArray)
    {
        await using var host = await FixtureHost.StartAsync(r => (r.Host, r.Path) switch
        {
            ("aiapi.world", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/vector","type":"embedding"}]}"""),
            ("api.case.dev", "/llm/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/chat","owned_by":"vendor"}]}"""),
            ("api.case.dev", "/voice/v1/voices") => FixtureHost.Json("""{"voices":[{"voice_id":"voice-1","name":"Sample"}]}"""),
            ("api.cometapi.com", "/v1/models") => FixtureHost.Json(bareArray ? """[{"id":"gpt-4o-mini-tts"}]""" : """{"data":[{"id":"gpt-4o-mini-tts"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, aiApiWorldCaseDevCometApi: true);
        using var response = await host.GetAsync("/v1/models", AiApiWorld, CaseDev, Comet);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(m => m!["id"]!.GetValue<string>(), m => (string?)m!["type"]);
        Assert.Equal("embedding", models["aiapiworld/vendor/vector"]);
        Assert.Equal("language", models["casedev/vendor/chat"]);
        Assert.Equal("transcription", models["casedev/universal-3-pro"]);
        Assert.Equal("speech", models["casedev/eleven_multilingual_v2/voice-1"]);
        Assert.Equal("speech", models["cometapi/gpt-4o-mini-tts"]);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + (r.Host switch
        {
            "aiapi.world" => AiApiWorld.Item2, "api.case.dev" => CaseDev.Item2, _ => Comet.Item2,
        }), r.Headers["Authorization"]));
    }

    [Fact]
    public async Task Case_dev_speech_maps_the_voice_model_and_streams_without_losing_options()
    {
        await using var host = await FixtureHost.StartAsync(_ => Audio(), aiApiWorldCaseDevCometApi: true);
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"casedev/eleven_multilingual_v2/voice-1","text":"hello","voice":"ignored","outputFormat":"pcm","language":"nl",
             "speed":1.2,"providerOptions":{"casedev":{"voice_id":"ignored","model_id":"ignored","output_format":"ignored","voice_settings":{"stability":0.5}}}}
            """, CaseDev);
        var body = await Body(sdk);
        Assert.Equal("pcm_24000", (string?)body["audio"]!["format"]);
        Assert.Equal("audio/pcm", (string?)body["audio"]!["mediaType"]);
        Assert.Contains("speech-1", body["providerMetadata"]!.ToJsonString());
        Assert.DoesNotContain("private", body.ToJsonString());
        var speak = Assert.Single(host.Requests);
        Assert.Equal("/voice/v1/speak", speak.Path);
        Assert.Equal("eleven_multilingual_v2", (string?)speak.Body!["model_id"]);
        Assert.Equal("voice-1", (string?)speak.Body["voice_id"]);
        Assert.Equal("nl", (string?)speak.Body["language_code"]);
        Assert.Equal(0.5, (double?)speak.Body["voice_settings"]!["stability"]);
        Assert.Null(speak.Body["speed"]);

        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"casedev/eleven_multilingual_v1","input":"hi","voice":"voice-2","stream_format":"sse",
             "casedev":{"output_format":"mp3_22050_32","voice_settings":{"flag":false}}}
            """, CaseDev);
        var stream = await GatewayTests.Success(sse);
        Assert.Contains("speech.audio.delta", stream);
        Assert.Contains("speech.audio.done", stream);
        var streamed = Assert.Single(host.Requests, r => r.Path == "/voice/v1/speak/stream");
        Assert.Equal("mp3_22050_32", (string?)streamed.Body!["output_format"]);
        Assert.Equal("voice-2", (string?)streamed.Body["voice_id"]);
        Assert.Equal(false, (bool?)streamed.Body["voice_settings"]!["flag"]);

        using var web = await host.PostAsync(WebChat, """
            {"model":"casedev/eleven_multilingual_v1","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, CaseDev);
        Assert.Contains("data:audio/mpeg;base64,", await GatewayTests.Success(web));
        Assert.Equal("/voice/v1/speak/stream", host.Requests.Last().Path);
    }

    [Fact]
    public async Task Comet_speech_uses_typed_fields_and_a_web_chat_speech_turn_uses_audio()
    {
        await using var host = await FixtureHost.StartAsync(_ => Audio(), aiApiWorldCaseDevCometApi: true);
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"cometapi/gpt-4o-mini-tts","text":"hello","voice":"alloy","outputFormat":"wav","speed":1.2,
             "providerOptions":{"cometapi":{"voice":"ignored","VOICE":"ignored","input":"ignored","speed":2,"SPEED":2,"future":{"flag":null}}}}
            """, Comet);
        Assert.Equal("audio/wav", (string?)(await Body(sdk))["audio"]!["mediaType"]);
        var called = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/speech", called.Path);
        Assert.Equal("hello", (string?)called.Body!["input"]);
        Assert.Equal("alloy", (string?)called.Body["voice"]);
        Assert.Equal(1.2, (double?)called.Body["speed"]);
        Assert.Equal("{\"flag\":null}", called.Body["future"]!.ToJsonString());
        Assert.DoesNotContain("ignored", called.Body.ToJsonString());
        Assert.Null(called.Body["SPEED"]);

        using var web = await host.PostAsync(WebChat, """
            {"model":"cometapi/gpt-4o-mini-tts","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "providerMetadata":{"cometapi":{"voice":"nova"}}}
            """, Comet);
        Assert.Contains("data:audio/mpeg;base64,", await GatewayTests.Success(web));
        Assert.All(host.Requests, r => Assert.Equal("/v1/audio/speech", r.Path));
        Assert.Equal("nova", (string?)host.Requests.Last().Body!["voice"]);

        using var chat = await host.PostAsync(Chat, """
            {"model":"cometapi/gpt-4o-mini-tts","messages":[{"role":"user","content":"hello"}],
             "audio":{"voice":"alloy","format":"wav"},"cometapi":{"future":{"flag":true}}}
            """, Comet);
        Assert.Contains("YXVkaW8=", await GatewayTests.Success(chat));
        var chatSpeech = host.Requests.Last();
        Assert.Equal("/v1/audio/speech", chatSpeech.Path);
        Assert.Equal("alloy", (string?)chatSpeech.Body!["voice"]);
        Assert.Equal(true, (bool?)chatSpeech.Body["future"]!["flag"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Case_dev_transcription_isolates_storage_credentials_and_cleans_up_even_on_failure(bool failed)
    {
        await using var host = await FixtureHost.StartAsync(r => (r.Method, r.Path) switch
        {
            ("POST", "/vault") => FixtureHost.Json("""{"id":"temporary"}"""),
            ("POST", "/vault/temporary/upload") => FixtureHost.Json("""{"uploadUrl":"https://storage.example.test/upload?signature=opaque","objectId":"source"}"""),
            ("PUT", "/upload?signature=opaque") => new(HttpStatusCode.OK),
            ("POST", "/voice/transcription") => FixtureHost.Json("""{"id":"job"}"""),
            ("GET", "/voice/transcription/job") => FixtureHost.Json(failed ? """{"status":"failed"}""" : """{"status":"completed","result_object_id":"result"}"""),
            ("GET", "/vault/temporary/objects/result/download") => FixtureHost.Json("""
                {"text":"hello","language_code":"en","audio_duration":1.25,"utterances":[{"text":"hello","speaker":"A","start":250,"end":1250}],"native":{"score":0.9}}
                """),
            ("DELETE", "/vault/temporary?async=false") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(r.Path)
        }, aiApiWorldCaseDevCometApi: true);

        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"casedev/universal-3-pro","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"casedev":{"vault_id":"untrusted","OBJECT_ID":"untrusted","audio_url":"untrusted","speech_models":["untrusted"],"language":"en","options":{"diarize":true}}}}
            """, CaseDev);
        if (failed) Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        else
        {
            var body = await Body(response);
            Assert.Equal("hello", (string?)body["text"]);
            Assert.Equal("A: hello", (string?)body["segments"]![0]!["text"]);
            Assert.Equal(0.25, (double?)body["segments"]![0]!["startSecond"]);
            Assert.Equal(0.9, (double?)body["response"]!["body"]!["native"]!["score"]);
        }

        var upload = Assert.Single(host.Requests, r => r.Method == "PUT");
        Assert.Equal("storage.example.test", upload.Host);
        Assert.Equal("\u0001\u0002\u0003", upload.RawBody);
        Assert.False(upload.Headers.ContainsKey("Authorization"));
        Assert.False(upload.Headers.ContainsKey(CaseDev.Item1));
        Assert.All(host.Requests.Where(r => r.Host == "api.case.dev"), r => Assert.Equal("Bearer test-casedev", r.Headers["Authorization"]));
        var job = Assert.Single(host.Requests, r => r.Method == "POST" && r.Path == "/voice/transcription").Body!;
        Assert.Equal("temporary", (string?)job["vault_id"]);
        Assert.Equal("source", (string?)job["object_id"]);
        Assert.Equal("universal-3-pro", (string?)job["speech_models"]![0]);
        Assert.Equal("en", (string?)job["language_code"]);
        Assert.True((bool?)job["options"]!["diarize"]);
        Assert.DoesNotContain("untrusted", job.ToJsonString());
        Assert.Equal("DELETE", host.Requests.Last().Method);
    }

    [Fact]
    public async Task Case_dev_multipart_transcription_accepts_JSON_options_and_emits_buffered_openai_events()
    {
        await using var host = await FixtureHost.StartAsync(r => (r.Method, r.Path) switch
        {
            ("POST", "/vault") => FixtureHost.Json("""{"id":"temporary"}"""),
            ("POST", "/vault/temporary/upload") => FixtureHost.Json("""{"upload_url":"https://storage.example.test/upload","object_id":"source"}"""),
            ("PUT", "/upload") => new(HttpStatusCode.OK),
            ("POST", "/voice/transcription") => FixtureHost.Json("""{"id":"job"}"""),
            ("GET", "/voice/transcription/job") => FixtureHost.Json("""{"status":"completed","text":"hello"}"""),
            ("DELETE", "/vault/temporary?async=false") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(r.Path)
        }, aiApiWorldCaseDevCometApi: true);
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var form = new MultipartFormDataContent();
        form.Add(file, "file", "voice.wav");
        form.Add(new StringContent("casedev/universal-3-pro"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"casedev":{"native":{"diarization":true}}}"""), "providerOptions");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, CaseDev);
        var result = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.delta", result);
        Assert.Contains("transcript.text.done", result);
        Assert.Contains("hello", result);
        Assert.True((bool?)Assert.Single(host.Requests, r => r.Path == "/voice/transcription").Body!["native"]!["diarization"]);
    }

    [Fact]
    public async Task Case_dev_skills_page_version_and_produce_a_safe_markdown_archive()
    {
        await using var host = await FixtureHost.StartAsync(r => r.Path switch
        {
            "/skills/custom?limit=100" => FixtureHost.Json("""{"skills":[{"slug":"write","name":"Writing","version":2}],"next_cursor":"next page","has_more":true}"""),
            "/skills/custom?limit=100&cursor=next%20page" => FixtureHost.Json("""{"skills":[{"slug":"review"}],"has_more":false}"""),
            "/skills/write" => FixtureHost.Json("""{"slug":"write","name":"Writing","summary":"Edit clearly","version":"2","content":"Use plain language."}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, aiApiWorldCaseDevCometApi: true);
        using var list = await host.GetAsync("/v1/skills", CaseDev);
        var skills = (await Body(list))["data"]!.AsArray();
        Assert.Contains(skills, s => (string?)s?["id"] == "casedev/review");
        Assert.Contains(skills, s => (string?)s?["id"] == "casedev/write" && (string?)s["latest_version"] == "2");
        using var versions = await host.GetAsync("/v1/skills/casedev/write/versions", CaseDev);
        var version = Assert.Single((await Body(versions))["data"]!.AsArray());
        Assert.Equal("casedev/write:2", (string?)version!["id"]);
        using var zip = await host.GetAsync("/v1/skills/casedev/write/versions/2/content", CaseDev);
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync());
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("write/SKILL.md", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        var markdown = await reader.ReadToEndAsync();
        Assert.Contains("name: write", markdown);
        Assert.Contains("Use plain language.", markdown);
        using var missing = await host.GetAsync("/v1/skills/casedev/write/versions/3/content", CaseDev);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static HttpResponseMessage Audio()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("audio")) };
        response.Content.Headers.ContentType = new("application/octet-stream");
        response.Headers.Add("x-request-id", "speech-1");
        response.Headers.Add("Set-Cookie", "private=1");
        return response;
    }

    private static ((string, string) Key, string Host, string Prefix) Provider(string id) => id switch
    {
        "aiapiworld" => (AiApiWorld, "aiapi.world", ""),
        "casedev" => (CaseDev, "api.case.dev", "/llm"),
        _ => (Comet, "api.cometapi.com", ""),
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
