using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class WriterSarvamNLPCloudTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Future = "{\"values\":[null,false,0,{\"later\":true}]}";
    private const string Apps = "/v1/applications?limit=100&type=generation";
    private const string Graphs = "/v1/graphs?limit=100";
    private const string Jobs = "/speech-to-text/job/v1";

    [Fact]
    public async Task Catalogs_are_key_scoped_and_preserve_native_model_aliases()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" when request.Host == "api.writer.com" => FixtureHost.Json("""{"models":[{"id":"palmyra-x5"}]}"""),
            Apps => FixtureHost.Json("""{"data":[{"id":"app-1","name":"First App"}],"has_more":true,"last_id":"app-1"}"""),
            Apps + "&after=app-1" => FixtureHost.Json("""{"data":[{"id":"app-2","name":"Second App"}]}"""),
            Graphs => FixtureHost.Json("""{"data":[{"id":"graph-1","name":"Research Notes"}]}"""),
            "/v2/models" => FixtureHost.Json("""{"data":[{"id":"vendor/Router"},{"id":"sarvam-105b"}]}"""),
            _ => throw Unexpected(request)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("writer/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("writer"), Key("sarvam"), Key("nlpcloud"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!, row => (string?)row!["type"]);
        foreach (var id in new[] { "writer/palmyra-x5", "writer/agent/first-app", "writer/agent/second-app", "writer/knowledge-graph",
            "writer/knowledge-graph/research-notes", "sarvam/vendor/Router", "sarvam/mayura:v1/translate-to/ta-IN",
            "sarvam/sarvam-translate:v1/translate/en-IN/to/ur-IN", "nlpcloud/gpt-oss-120b/kw-kp-extraction", "nlpcloud/nllb-200-3-3b/translate-to/eng_Latn" })
            Assert.Equal("language", models[id]);
        Assert.Equal("speech", models["sarvam/bulbul:v3"]);
        Assert.Equal("transcription", models["nlpcloud/whisper/asr"]);
        Assert.All(host.Requests.Where(request => request.Host == "api.writer.com"), request => Assert.Equal("Bearer writer-fixture", request.Headers["Authorization"]));
        Assert.Equal("sarvam-fixture", Assert.Single(host.Requests, request => request.Host == "api.sarvam.ai").Headers["api-subscription-key"]);
    }

    [Theory]
    [InlineData("writer/palmyra-x5", Chat, "/v1/chat", false)]
    [InlineData("writer/palmyra-x5", Responses, "/v1/chat", true)]
    [InlineData("writer/palmyra-x5", Web, "/v1/chat", true)]
    [InlineData("sarvam/sarvam-105b", Messages, Chat, false)]
    [InlineData("sarvam/vendor/Router", Web, "/v2/chat/completions", true)]
    public async Task Compatible_chat_routes_and_forwards_unknown_fields(string model, string route, string expected, bool stream)
    {
        var id = model.Split('/')[0];
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        var input = Turn(route, model, stream, id);
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(id));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        if (route != Web) Assert.Contains("future_response", body);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(expected, upstream.Path);
        Assert.Equal(model[(id.Length + 1)..], (string?)upstream.Body!["model"]);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("Bearer " + id + "-fixture", upstream.Headers["Authorization"]);
        Assert.Equal(JsonNode.Parse(Future)!.ToJsonString(), upstream.Body["new_option"]!.ToJsonString());
        Assert.Null(upstream.Body["authorization"]);
        if (id == "sarvam") Assert.Equal("sarvam-fixture", upstream.Headers["api-subscription-key"]);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Writer_graph_queries_keep_raw_citations_and_stream_cumulative_answers(string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/graphs/question"
            ? request.Stream ? FixtureHost.Sse("""{"answer":"first "}""", """{"answer":"first second","source_detail":{"page":9}}""", "[DONE]")
                : FixtureHost.Json("""{"answer":"first second","source_detail":{"page":9}}""")
            : throw Unexpected(request));
        var input = Turn(route, "writer/knowledge-graph", stream, "writer");
        Options(input, route, "writer")["graph_ids"] = new JsonArray("graph-1");
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("writer"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("second", wire);
        Assert.Contains("source_detail", wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("graph-1", (string?)upstream.Body!["graph_ids"]![0]);
        Assert.Equal(stream, (bool?)upstream.Body["stream"]);
        Assert.NotEqual("spoofed", (string?)upstream.Body["question"]);
        Assert.NotNull(upstream.Body["new_option"]);
    }

    [Fact]
    public async Task Writer_application_uploads_polls_reports_progress_and_deletes_temporary_files()
    {
        await using var host = await Start(request => request.Path switch
        {
            Apps => FixtureHost.Json("""{"data":[{"id":"app-1","name":"Summarize","inputs":[{"name":"prompt","input_type":"text","required":true},{"name":"document","input_type":"file","required":true}]}]}"""),
            "/v1/files" => FixtureHost.Json("""{"id":"temp-file"}"""),
            "/v1/applications/app-1/jobs" => FixtureHost.Json("""{"id":"job-1","status":"in_progress","progress_detail":{"value":1}}"""),
            "/v1/applications/jobs/job-1" => FixtureHost.Json("""{"id":"job-1","status":"completed","data":{"suggestion":"job answer","future_result":[1,null]}}"""),
            "/v1/files/temp-file" when request.Method == "DELETE" => new(HttpStatusCode.NoContent),
            _ => throw Unexpected(request)
        });
        using var response = await host.PostAsync(Responses, $$"""
            {"model":"writer/agent/summarize","stream":true,"input":[{"role":"user","content":[{"type":"input_text","text":"Analyze this"},
              {"type":"input_file","file_data":"data:application/pdf;base64,AQID","filename":"report.pdf"}]}],
              "writer":{"poll_interval_ms":250,"new_option":{{Future}} } }
            """, Key("writer"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("response.in_progress", body);
        Assert.Contains("progress_detail", body);
        Assert.Contains("future_result", body);
        Assert.Contains("job answer", body);
        var job = Assert.Single(host.Requests, request => request.Path == "/v1/applications/app-1/jobs");
        Assert.Equal("Analyze this", (string?)job.Body!["inputs"]![0]!["value"]![0]);
        Assert.Equal("temp-file", (string?)job.Body["inputs"]![1]!["value"]![0]);
        Assert.Null(job.Body["poll_interval_ms"]);
        Assert.NotNull(job.Body["new_option"]);
        Assert.Equal("DELETE", host.Requests.Last().Method);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Web, true)]
    public async Task Sarvam_translation_uses_route_languages_and_keeps_chunk_metadata(string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/translate"
            ? FixtureHost.Json("""{"translated_text":"translated segment","translation_detail":[false,2]}""") : throw Unexpected(request));
        var input = Turn(route, "sarvam/mayura:v1/translate-to/hi-IN", stream, "sarvam");
        Options(input, route, "sarvam")["source_language_code"] = "spoofed";
        if (route == Responses) input["input"] = new string('x', 999) + "👩🏽‍💻 tail";
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("sarvam"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("translated segment", body);
        Assert.Contains("translation_detail", body);
        Assert.Equal(route == Responses ? 2 : 1, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("hi-IN", (string?)request.Body!["target_language_code"]);
            Assert.Equal("auto", (string?)request.Body["source_language_code"]);
            Assert.NotNull(request.Body["new_option"]);
            Assert.DoesNotContain("Authorization", request.Headers.Keys);
        });
        if (route == Responses) Assert.StartsWith("👩🏽‍💻", (string?)host.Requests.Last().Body!["input"]);
    }

    [Fact]
    public async Task Sarvam_speech_maps_batch_and_stream_options_without_echoing_base64_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/text-to-speech" => FixtureHost.Json("""{"audios":["AQID"],"request_id":"speech-id","speech_detail":{"cached":false}}"""),
            "/text-to-speech/stream" => Audio("audio/mpeg"),
            _ => throw Unexpected(request)
        });
        using var batch = await host.PostAsync("/api/speech", $$"""
            {"model":"sarvam/bulbul:v3","text":"read this","voice":"anushka","language":"hi-IN",
             "providerOptions":{"sarvam":{"new_option":{{Future}} } } }
            """, Key("sarvam"));
        var wire = await GatewayTests.Success(batch);
        Assert.Contains("speech_detail", wire);
        Assert.DoesNotContain("audios", wire);
        Assert.Equal("hi-IN", (string?)host.Requests.First().Body!["language_code"]);
        Assert.Equal("anushka", (string?)host.Requests.First().Body!["speaker"]);
        Assert.NotNull(host.Requests.First().Body!["new_option"]);
        using var stream = await host.PostAsync("/v1/audio/speech", """
            {"model":"sarvam/bulbul:v3","input":"read this","stream_format":"sse","response_format":"mp3"}
            """, Key("sarvam"));
        Assert.Contains("AQID", await GatewayTests.Success(stream));
        Assert.Equal("mp3", (string?)host.Requests.Last().Body!["output_audio_codec"]);
    }

    [Fact]
    public async Task Sarvam_batch_transcription_keeps_result_fields_without_storage_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            Jobs => FixtureHost.Json("""{"job_id":"job_1"}"""),
            Jobs + "/upload-files" => FixtureHost.Json("""{"upload_urls":{"audio.wav":{"file_url":"https://blob.example.net/input?sig=upload-private"}}}"""),
            Jobs + "/job_1/start" => new(HttpStatusCode.NoContent),
            Jobs + "/job_1/status" => FixtureHost.Json("""{"job_state":"Completed","job_details":[{"outputs":[{"file_name":"out.json"}]}]}"""),
            Jobs + "/download-files" => FixtureHost.Json("""{"download_urls":{"out.json":{"file_url":"https://blob.example.net/result?sig=download-private"}}}"""),
            "/input?sig=upload-private" when request.Method == "PUT" => new(HttpStatusCode.Created),
            "/result?sig=download-private" => FixtureHost.Json("""
                {"transcript":"result text","language_code":"hi-IN","timestamps":{"words":["result"],"start_time_seconds":[0],"end_time_seconds":[1]},
                 "new_field":{"quality":9},"signed_url":"https://blob.example.net/result?sig=download-private"}
                """),
            _ => throw Unexpected(request)
        });
        using var response = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"sarvam/saaras:v4","audio":"AQID","mediaType":"audio/wav","providerOptions":{"sarvam":{"mode":"translate","new_option":{{Future}} } } }
            """, Key("sarvam"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("result text", body);
        Assert.Contains("new_field", body);
        Assert.DoesNotContain("-private", body);
        var request = Assert.Single(host.Requests, upstream => upstream.Path == Jobs);
        Assert.Equal("translate", (string?)request.Body!["job_parameters"]!["mode"]);
        Assert.NotNull(request.Body["job_parameters"]!["new_option"]);
        Assert.All(host.Requests.Where(upstream => upstream.Host == "blob.example.net"), upstream =>
        {
            Assert.False(upstream.Headers.ContainsKey("api-subscription-key"));
            Assert.False(upstream.Headers.ContainsKey("Authorization"));
        });
    }

    [Theory]
    [InlineData("gpt-oss-120b/paraphrasing", "paraphrasing", "paraphrased_text", "text")]
    [InlineData("gpt-oss-120b/summarization", "summarization", "summary_text", "text")]
    [InlineData("gpt-oss-120b/intent-classification", "intent-classification", "intent", "text")]
    [InlineData("gpt-oss-120b/code-generation", "code-generation", "generated_code", "instruction")]
    [InlineData("gpt-oss-120b/gs-correction", "gs-correction", "correction", "text")]
    [InlineData("gpt-oss-120b/kw-kp-extraction", "kw-kp-extraction", "keywords_and_keyphrases", "text")]
    [InlineData("nllb-200-3-3b/translate-to/eng_Latn", "translation", "translation_text", "text")]
    public async Task NLPCloud_native_tasks_are_dispatched_without_chatbot_fallback(string model, string task, string field, string inputField)
    {
        await using var host = await Start(_ => FixtureHost.Json($$"""{"{{field}}":"task answer","raw_result":{{Future}} }"""));
        var input = Turn(Messages, "nlpcloud/" + model, true, "nlpcloud");
        using var response = await host.PostAsync(Messages, input.ToJsonString(), Key("nlpcloud"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("task answer", body);
        Assert.Contains("raw_result", body);
        var request = Assert.Single(host.Requests);
        Assert.Equal(task == "translation" ? "/v1/nllb-200-3-3b/translation" : "/v1/gpu/gpt-oss-120b/" + task, request.Path);
        Assert.Equal("Token nlpcloud-fixture", request.Headers["Authorization"]);
        Assert.NotNull(request.Body![inputField]);
        Assert.NotNull(request.Body["new_option"]);
        Assert.Null(request.Body["stream"]);
    }

    [Theory]
    [InlineData("text/plain", "first\0 second[DONE]")]
    [InlineData("text/event-stream", "data: first\n\ndata:  second\n\ndata: [DONE]\n\n")]
    public async Task NLPCloud_chatbot_streams_sse_and_legacy_text(string contentType, string payload)
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, contentType) });
        using var response = await host.PostAsync(Chat, """
            {"model":"nlpcloud/gpt-oss-120b","stream":true,"messages":[{"role":"system","content":"rules"},{"role":"user","content":"first question"},
             {"role":"assistant","content":"old answer"},{"role":"user","content":"again"}],"nlpcloud":{"gpu":false,"lang":"fra_Latn"}}
            """, Key("nlpcloud"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("first", wire);
        Assert.Contains(" second", wire);
        Assert.DoesNotContain("[DONE][DONE]", wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1/fra_Latn/gpt-oss-120b/chatbot", request.Path);
        Assert.Equal("rules", (string?)request.Body!["context"]);
        Assert.Equal("old answer", (string?)request.Body["history"]![0]!["response"]);
        Assert.Equal("again", (string?)request.Body["input"]);
        Assert.True((bool?)request.Body["stream"]);
        Assert.Null(request.Body["lang"]);
    }

    [Fact]
    public async Task NLPCloud_speech_fetches_assets_without_keys_and_asr_forwards_url_to_provider()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/gpu/speech-t5/speech-synthesis" => FixtureHost.Json("""{"url":"https://audio.example.net/output?sig=private","receipt":{"duration":1}}"""),
            "/output?sig=private" => Audio("audio/wav"),
            "/v1/gpu/whisper/asr" => FixtureHost.Json("""{"text":"asr text","segments":[{"text":"asr text","start":0,"end":1}],"trace":{"ok":true}}"""),
            _ => throw Unexpected(request)
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"nlpcloud/speech-t5","text":"hello","voice":"man"}""", Key("nlpcloud"));
        var speechWire = await GatewayTests.Success(speech);
        Assert.Contains("receipt", speechWire);
        Assert.Contains("AQID", speechWire);
        Assert.DoesNotContain("sig=private", speechWire);
        using var transcript = await host.PostAsync(Responses, """
            {"model":"nlpcloud/whisper/asr","input":[{"role":"user","content":[{"type":"input_file","file_url":"https://user.example.net/input.wav"}]}],
             "nlpcloud":{"input_language":"en","new_option":[1,false]}}
            """, Key("nlpcloud"));
        var transcriptWire = await GatewayTests.Success(transcript);
        Assert.Contains("asr text", transcriptWire);
        Assert.Contains("trace", transcriptWire);
        Assert.Equal(3, host.Requests.Count);
        Assert.DoesNotContain(host.Requests, request => request.Host == "user.example.net");
        Assert.False(Assert.Single(host.Requests, request => request.Host == "audio.example.net").Headers.ContainsKey("Authorization"));
        var asr = host.Requests.Last();
        Assert.Equal("https://user.example.net/input.wav", (string?)asr.Body!["url"]);
        Assert.Equal("en", (string?)asr.Body["input_language"]);
        Assert.Null(asr.Body["encoded_file"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddWriter().AddSarvam().AddNLPCloud(),
            additionalHttpClients: ["writer", "writer-attachments", "sarvam", "sarvam-storage", "nlpcloud", "nlpcloud-assets"]);

    private static JsonObject Turn(string route, string model, bool stream, string provider)
    {
        var request = GatewayTests.Request(route, model, stream);
        var options = JsonNode.Parse($$"""{"new_option":{{Future}},"model":"spoofed","stream":false,"authorization":"spoofed"}""")!;
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        return request;
    }
    private static JsonObject Options(JsonObject request, string route, string provider)
        => (route == Web ? request["providerMetadata"]![provider] : request[provider])!.AsObject();
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", provider + "-fixture");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static InvalidOperationException Unexpected(FixtureHost.UpstreamRequest request) => new($"Unexpected upstream {request.Method} {request.Host}{request.Path}.");
    private static HttpResponseMessage Audio(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
