using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class KraftonMsingiSTTAITests
{
    private static readonly (string, string) Raon = ("X-KraftonAI-Key", "raon-test-key"), Msingi = ("X-MsingiAI-Key", "msingi-test-key"),
        Stt = ("X-STTAI-Key", "stt-test-key");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses";
    private const string Speech = "/v1/audio/speech", Transcription = "/v1/audio/transcriptions";
    private const string Models = """
        [{"id":"internal-one","logical_name":"tts-fast","capability":"tts"},
         {"id":"internal-two","logical_name":"asr-general","capability":"asr"},
         {"logical_name":"ignored","capability":"unknown"}]
        """;

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(r => r is { Host: "api.msingiai.com", Path: "/v1/models" } ? Json(Models) : respond(r),
            services => services.AddKraftonAI().AddMsingiAI().AddSTTAI(), additionalHttpClients: ["kraftonai", "msingiai", "sttai"]);

    [Fact]
    public async Task Discovery_uses_live_ids_and_keeps_custom_voices_scoped_to_the_workspace()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("raon-api.krafton.ai", "/v1/models") => Json("""{"data":[{"id":"raon-1-mini"}]}"""),
            ("api.stt.ai", "/v1/models") => Json("""{"models":[{"id":"medium"},{"id":"large-v3","paid_only":true}]}"""),
            ("api.msingiai.com", "/v1/voices") => r.Headers["Authorization"] == "Bearer " + Msingi.Item2
                ? Json("""{"voices":[{"id":"male","label":"Male","kind":"catalog"},{"id":"custom_A","label":"Private","kind":"custom"}]}""")
                : Json("""{"voices":[]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var first = await host.GetAsync("/v1/models", Raon, Msingi, Stt);
        var wire = await GatewayTests.Success(first);
        var cards = JsonNode.Parse(wire)!["data"]!.AsArray().ToDictionary(m => (string)m!["id"]!);
        Assert.Equal("language", (string?)cards["kraftonai/raon-1-mini"]!["type"]);
        Assert.Equal("speech", (string?)cards["msingiai/tts-fast"]!["type"]);
        Assert.Equal("transcription", (string?)cards["msingiai/asr-general"]!["type"]);
        Assert.Equal("voice", (string?)cards["msingiai/tts-fast/custom_A"]!["tags"]![0]);
        Assert.Contains("msingiai/tts-fast/male", cards.Keys);
        Assert.DoesNotContain("ignored", wire);
        Assert.DoesNotContain("internal-one", wire);
        Assert.Equal("transcription", (string?)cards["sttai/large-v3"]!["type"]);
        Assert.Equal("translate", (string?)cards["sttai/MadLAD-400"]!["tags"]![0]);
        Assert.Equal("embedding", (string?)cards["sttai/all-MiniLM-L6-v2"]!["type"]);
        Assert.DoesNotContain("sttai/small", cards.Keys);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "api.stt.ai").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Raon.Item2, Assert.Single(host.Requests, r => r.Host == "raon-api.krafton.ai").Headers["Authorization"]);
        using var second = await host.GetAsync("/v1/models", (Msingi.Item1, "another-workspace"));
        Assert.DoesNotContain("custom_A", await GatewayTests.Success(second));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task Raon_native_protocols_keep_replay_tools_formats_and_search(string path, bool stream)
    {
        await using var host = await Start(Reply);
        var input = JsonNode.Parse(path switch
        {
            Chat => """
                {"messages":[{"role":"user","content":"Read"},{"role":"assistant","content":null,"reasoning":"plan","tool_calls":[{"type":"function","id":"t","function":{"name":"read","arguments":"{}"}}]},
                {"role":"tool","tool_call_id":"t","content":"ok"}],"tools":[{"type":"function","function":{"name":"read","parameters":{"type":"object"}}}],
                "response_format":{"type":"json_schema","json_schema":{"name":"result","schema":{"type":"object"}}},"web_search_options":{"search_context_size":"low"}}
                """,
            Responses => """
                {"store":false,"input":[{"type":"reasoning","id":"rs_x","summary":[{"type":"summary_text","text":"plan"}]},
                {"type":"function_call","call_id":"t","name":"read","arguments":"{}"},{"type":"function_call_output","call_id":"t","output":"ok"}],
                "text":{"format":{"type":"json_schema","name":"result","schema":{"type":"object"}}},"tools":[{"type":"web_search","filters":{"allowed_domains":["example.org"]}}]}
                """,
            _ => """
                {"max_tokens":512,"messages":[{"role":"user","content":"Read"},{"role":"assistant","content":[{"type":"thinking","thinking":"plan","signature":"sig"},
                {"type":"tool_use","id":"t","name":"read","input":{}}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":"ok"}]}],
                "tools":[{"type":"web_search_20250305","name":"web_search","max_uses":3}],"tool_choice":{"type":"auto"}}
                """
        })!.AsObject();
        input["model"] = "kraftonai/raon-1-mini";
        input["stream"] = stream;
        using var response = await host.PostAsync(path, input.ToJsonString(), Raon);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var post = Assert.Single(host.Requests);
        Assert.Equal("raon-api.krafton.ai", post.Host);
        Assert.Equal(path, post.Path);
        Assert.Equal(stream, post.Stream);
        var body = post.Body!;
        Assert.Equal("raon-1-mini", (string?)body["model"]);
        Assert.Contains("plan", body.ToJsonString());
        Assert.Contains("ok", body.ToJsonString());
        Assert.True(JsonNode.DeepEquals(input["tools"], body["tools"]));
        if (path == Messages)
        {
            Assert.Equal(Raon.Item2, post.Headers["x-api-key"]);
            Assert.False(post.Headers.ContainsKey("Authorization"));
            Assert.Equal("2023-06-01", post.Headers["anthropic-version"]);
            Assert.Equal("sig", (string?)body["messages"]![1]!["content"]![0]!["signature"]);
        }
        else
        {
            Assert.Equal("Bearer " + Raon.Item2, post.Headers["Authorization"]);
            Assert.Contains("json_schema", body.ToJsonString());
            if (path == Chat)
            {
                Assert.Null(body["messages"]![1]!["reasoning"]);
                Assert.Equal("plan", (string?)body["messages"]![1]!["reasoning_content"]);
                Assert.Equal("low", (string?)body["web_search_options"]!["search_context_size"]);
            }
            else Assert.Null(body["previous_response_id"]);
        }
    }

    [Fact]
    public async Task Raon_native_search_preserves_server_tool_results_citations_and_last_turn_usage()
    {
        await using var host = await Start(r => r.Path switch
        {
            Messages => Json("""
                {"id":"m","type":"message","model":"raon-1-mini","role":"assistant","stop_reason":"end_turn",
                "content":[{"type":"server_tool_use","id":"s","name":"web_search","input":{"query":"news"}},
                {"type":"web_search_tool_result","tool_use_id":"s","content":[]},
                {"type":"text","text":"answer","citations":[{"type":"web_search_result_location","url":"https://example.org/","title":"News"}]}],
                "usage":{"input_tokens":24,"output_tokens":6,"server_tool_use":{"web_search_requests":2}}}
                """),
            Responses => Json("""
                {"id":"r","object":"response","model":"raon-1-mini","status":"completed","created_at":1,"output":[
                {"type":"web_search_call","id":"s","status":"completed","action":{"type":"search","query":"news"}},
                {"type":"message","role":"assistant","id":"a","status":"completed","content":[{"type":"output_text","text":"answer",
                "annotations":[{"type":"url_citation","url":"https://example.org/","title":"News","start_index":0,"end_index":6}]}]}],
                "usage":{"input_tokens":24,"output_tokens":6,"total_tokens":30}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var messages = await host.PostAsync(Messages, """
            {"model":"kraftonai/raon-1-mini","messages":[{"role":"user","content":"news"}],"max_tokens":512,
             "tools":[{"type":"web_search_20250305","name":"web_search"}]}
            """, Raon);
        var m = JsonNode.Parse(await GatewayTests.Success(messages))!;
        Assert.Equal(2, (int)m["usage"]!["server_tool_use"]!["web_search_requests"]!);
        Assert.Equal("web_search_tool_result", (string?)m["content"]![1]!["type"]);
        Assert.Equal("https://example.org/", (string?)m["content"]![2]!["citations"]![0]!["url"]);
        using var responses = await host.PostAsync(Responses, """
            {"model":"kraftonai/raon-1-mini","input":"news","tools":[{"type":"web_search"}]}
            """, Raon);
        var result = JsonNode.Parse(await GatewayTests.Success(responses))!;
        Assert.Equal(24, (int)result["usage"]!["input_tokens"]!);
        Assert.Equal("web_search_call", (string?)result["output"]![0]!["type"]);
        Assert.Equal("https://example.org/", (string?)result["output"]![1]!["content"]![0]!["annotations"]![0]!["url"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Raon_compatibility_chat_replays_returned_reasoning_and_surfaces_last_chunk_citations()
    {
        await using var host = await Start(_ => Sse(
            """{"id":"c","choices":[{"index":0,"delta":{"reasoning":"plan"}}]}""",
            """{"id":"c","choices":[{"index":0,"delta":{"content":"answer"}}]}""",
            """{"id":"c","choices":[{"index":0,"finish_reason":"stop","delta":{"annotations":[{"type":"url_citation","url_citation":{"url":"https://example.org/","title":"Source","start_index":0,"end_index":6}}]}}]}""",
            """{"id":"c","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":4,"total_tokens":16,"completion_tokens_details":{"reasoning_tokens":2}}}""", "[DONE]"));
        var input = JsonNode.Parse("""
            {"model":"kraftonai/raon-1-mini","providerMetadata":{"kraftonai":{"web_search_options":{}}},"messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"Search"}]}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", input.ToJsonString(), Raon);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("source-url", wire);
        Assert.Contains("https://example.org/", wire);
        Assert.Contains("reasoning_tokens", wire);
        Assert.DoesNotContain("cost", wire);
        var end = wire.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])!)
            .Single(part => (string?)part["type"] == "reasoning-end");
        var messages = input["messages"]!.AsArray();
        messages.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "reasoning", ["text"] = "plan", ["providerMetadata"] = end["providerMetadata"]!.DeepClone() },
            new JsonObject { ["type"] = "text", ["text"] = "answer" }) });
        messages.Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"Next"}]}"""));
        input.AsObject().Remove("providerMetadata");
        using var next = await host.PostAsync("/api/chat", input.ToJsonString(), Raon);
        await GatewayTests.Success(next);
        Assert.NotNull(host.Requests.First().Body!["web_search_options"]);
        var replay = host.Requests.Last().Body!;
        Assert.Null(replay["web_search_options"]);
        Assert.Equal("plan", (string?)replay["messages"]![1]!["reasoning_content"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Msingi_speech_forwards_only_text_and_voice_and_preserves_binary_headers(bool stream)
    {
        var mime = stream ? "audio/pcm" : "audio/wav";
        await using var host = await Start(_ =>
        {
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            result.Headers.Add(stream ? "X-Stream-ID" : "X-Request-ID", "trace");
            if (!stream) result.Headers.Add("X-Sample-Rate", "24000");
            return result;
        });
        using var response = await host.PostAsync(Speech, stream
            ? """{"model":"msingiai/tts-fast/male","input":"Habari","stream_format":"audio"}"""
            : """{"model":"msingiai/tts-fast","input":"Habari","voice_id":"male","speed":1}""", Msingi);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("trace", response.Headers.GetValues(stream ? "X-Stream-ID" : "X-Request-ID").Single());
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Msingi.Item2, r.Headers["Authorization"]));
        var post = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(stream ? Speech + "/stream" : Speech, post.Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"text":"Habari","voice_id":"male"}"""), post.Body));
    }

    [Fact]
    public async Task Msingi_http_stream_and_chat_use_pcm_and_wav_respectively()
    {
        await using var host = await Start(r =>
        {
            var result = new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3, 4]) };
            result.Content.Headers.ContentType = new(r.Path == Speech ? "audio/wav" : "audio/pcm");
            if (r.Path != Speech) result.Headers.Add("X-Stream-ID", "stream-one");
            return result;
        });
        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"msingiai/tts-fast","text":[{"text":"Habari"}],"providerOptions":{"msingiai":{"voice_id":"male"}}}
            """, Msingi);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("48000", events);
        Assert.Contains("stream-one", events);
        Assert.Contains("AQIDBA==", events);
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"msingiai/tts-fast","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Habari"}]}]}
            """, Msingi);
        var parts = await GatewayTests.Success(chat);
        Assert.Contains("tool-output-available", parts);
        Assert.Contains("audio/wav", parts);
        Assert.Equal("male", (string?)Assert.Single(host.Requests, r => r.Path == Speech + "/stream").Body!["voice_id"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"text":"Habari"}"""), Assert.Single(host.Requests, r => r.Path == Speech).Body));
    }

    [Fact]
    public async Task Stt_chat_video_is_a_single_file_upload_with_scoped_options()
    {
        await using var host = await Start(_ => Json("""{"text":"Hello","duration":1.25,"segments":[],"no_speech":false}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"sttai/medium","messages":[{"role":"user","id":"u","parts":[{"type":"file","filename":"clip.mp4","mediaType":"video/mp4","url":"data:video/mp4;base64,AQID"}]}],
             "providerMetadata":{"sttai":{"diarize":false,"speakers":0}}}
            """, Stt);
        var result = await GatewayTests.Success(response);
        Assert.Contains("tool-output-available", result);
        Assert.Contains("Hello", result);
        var post = Assert.Single(host.Requests);
        Assert.Contains("clip.mp4", post.RawBody);
        Assert.Contains("\r\n\r\nfalse\r\n", post.RawBody);
        Assert.Contains("\r\n\r\n0\r\n", post.RawBody);
    }

    [Fact]
    public async Task Msingi_rejects_wrong_capabilities_and_does_not_play_error_bodies()
    {
        await using var host = await Start(_ => Json("""{"error":"insufficient balance"}""", HttpStatusCode.PaymentRequired));
        using var invalid = await host.PostAsync(Speech, """{"model":"msingiai/asr-general","input":"Hi"}""", Msingi);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var error = await host.PostAsync(Speech, """{"model":"msingiai/tts-fast","input":"Hi"}""", Msingi);
        Assert.False(error.IsSuccessStatusCode);
        Assert.NotEqual("audio/wav", error.Content.Headers.ContentType?.MediaType);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Msingi_transcription_upload_is_file_only_and_preserves_detection_and_request_id()
    {
        const string transcript = """{"text":"Habari","model":"asr-general","duration":3.4,"speech_detected":true,"request_id":"req_x"}""";
        await using var host = await Start(_ => Json(transcript));
        using var form = Upload("msingiai/asr-general", "json");
        using var response = await host.PostFormAsync(Transcription, form, Msingi);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(transcript), JsonNode.Parse(await GatewayTests.Success(response))));
        var post = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(Transcription, post.Path);
        Assert.Contains("voice.wav", post.RawBody);
        Assert.DoesNotContain("model", post.RawBody);
        Assert.DoesNotContain("response_format", post.RawBody);
        Assert.DoesNotContain("language", post.RawBody);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("txt")]
    [InlineData("srt")]
    [InlineData("vtt")]
    public async Task Stt_transcription_passes_native_fields_and_preserves_words_and_subtitles(string format)
    {
        const string transcript = """{"text":"Hi","language":"en","duration":1.2,"no_speech":false,"segments":[{"start":0,"end":1,"text":"Hi","speaker":"A","confidence":0.9,"words":[{"word":"Hi","start":0,"end":1}]}]}""";
        await using var host = await Start(_ => format == "json" ? Json(transcript) : new HttpResponseMessage { Content = new StringContent("caption") });
        using var form = Upload("sttai/medium", format);
        form.Add(new StringContent("false"), "diarize");
        form.Add(new StringContent("0"), "speakers");
        using var response = await host.PostFormAsync(Transcription, form, Stt);
        var result = await GatewayTests.Success(response);
        if (format == "json") Assert.True(JsonNode.DeepEquals(JsonNode.Parse(transcript), JsonNode.Parse(result)));
        else Assert.Equal("caption", result);
        var post = Assert.Single(host.Requests);
        Assert.Equal("/v1/transcribe", post.Path);
        Assert.Equal("Bearer " + Stt.Item2, post.Headers["Authorization"]);
        foreach (var value in new[] { format, "medium", "auto", "false", "0" }) Assert.Contains($"\r\n\r\n{value}\r\n", post.RawBody);
    }

    [Fact]
    public async Task Stt_silence_is_success_with_native_duration_and_explanation()
    {
        await using var host = await Start(_ => Json("""{"text":"","segments":[],"no_speech":true,"duration":12,"message":"No speech detected."}"""));
        using var response = await host.PostAsync("/api/transcriptions", """{"model":"sttai/small","audio":"AQID","mediaType":"audio/wav"}""", Stt);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("", (string?)body["text"]);
        Assert.True((bool)body["providerMetadata"]!["sttai"]!["no_speech"]!);
        Assert.Equal("No speech detected.", (string?)body["response"]!["body"]!["message"]);
        Assert.Equal(12, (int)body["usage"]!["duration"]!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stt_translation_is_one_native_call_without_a_model(bool batch)
    {
        await using var host = await Start(_ => Json(batch ? """{"translations":[{"translated_text":"Hola"},{"translated_text":"Mundo"}]}""" : """{"translated_text":"Hola"}"""));
        using var response = await host.PostAsync(batch ? Chat : "/api/chat", batch
            ? """{"model":"sttai/MadLAD-400","messages":[{"role":"user","content":"Hello"},{"role":"user","content":"World"}],"sttai":{"target":"es","source":"en"}}"""
            : """{"model":"sttai/MadLAD-400","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],"providerMetadata":{"sttai":{"target":"es"}}}""", Stt);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Hola", result);
        if (batch) Assert.Contains("Mundo", result);
        var post = Assert.Single(host.Requests);
        Assert.Equal("/v1/translate", post.Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(batch ? """{"texts":["Hello","World"],"source":"en","target":"es"}""" : """{"text":"Hello","target":"es"}"""), post.Body));
    }

    [Theory]
    [InlineData("/v1/embeddings")]
    [InlineData("/api/embeddings")]
    public async Task Stt_embeddings_preserve_order_and_do_not_invent_token_counts(string path)
    {
        await using var host = await Start(_ => Json(JsonSerializer.Serialize(new { dimensions = 384,
            embeddings = new[] { new double[384], Enumerable.Repeat(0.25, 384).ToArray() } })));
        using var response = await host.PostAsync(path, path == "/v1/embeddings"
            ? """{"model":"sttai/all-MiniLM-L6-v2","input":["one","two"]}"""
            : """{"model":"sttai/all-MiniLM-L6-v2","values":["one","two"]}""", Stt);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Null(result["usage"]);
        var vector = result["data"]?[1]?["embedding"] ?? result["embeddings"]![1]!;
        Assert.Equal(384, vector.AsArray().Count);
        Assert.Equal(0.25, (double)vector[0]!);
        var post = Assert.Single(host.Requests);
        Assert.Equal("/v1/embed", post.Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"texts":["one","two"]}"""), post.Body));
    }

    [Fact]
    public async Task Stt_translation_does_not_retranslate_completed_turns_or_guess_a_target()
    {
        await using var host = await Start(_ => Json("""{"translations":[{"translated_text":"Hola"},{"translated_text":"Mundo"}]}"""));
        using var invalid = await host.PostAsync(Chat, """{"model":"sttai/MadLAD-400","messages":[{"role":"user","content":"Hello"}]}""", Stt);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var result = await host.PostAsync(Chat, """
            {"model":"sttai/MadLAD-400","messages":[{"role":"user","content":"Old"},{"role":"assistant","content":"Viejo"},
             {"role":"user","content":[{"type":"text","text":"Hello"},{"type":"text","text":"World"}]}],"providerOptions":{"sttai":{"target":"es"}}}
            """, Stt);
        await GatewayTests.Success(result);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["Hello","World"]"""), Assert.Single(host.Requests).Body!["texts"]));
    }

    private static MultipartFormDataContent Upload(string model, string format) => new()
    {
        { new StringContent(model), "model" }, { new StringContent(format), "response_format" }, { new StringContent("auto"), "language" },
        { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "voice.wav" }
    };
}
