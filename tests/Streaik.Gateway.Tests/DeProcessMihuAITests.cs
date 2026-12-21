using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class DeProcessMihuAITests
{
    private static readonly (string, string) DePro = ("X-DeProcess-Key", "dpc-fixture");
    private static readonly (string, string) Mihu = ("X-MihuAI-Key", "mihu-fixture");
    private static readonly (string, string) Europe = ("X-MihuAI-Region", "eu"), Turkey = ("X-MihuAI-Region", "tr");
    private const string Audio = "/v1/audio/transcriptions";

    [Fact]
    public async Task Discovery_uses_public_DeProcess_catalog_and_Mihu_region_and_key_for_voice_shortcuts()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.deprocess.ai", "/v1/models") when request.Headers.ContainsKey("Authorization") => FixtureHost.Json(
                """{"data":[{"id":"ft:qwen3-8b:personal"},{"id":"llama3.2-3b","context_tokens":32768}]}"""),
            ("api.deprocess.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"llama3.2-3b","context_tokens":32768}]}"""),
            ("stt.eu.mihu.ai" or "stt.tr.mihu.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"umay"},{"id":"umay-stream"}]}"""),
            ("tts.eu.mihu.ai" or "tts.tr.mihu.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"mihu-ses-v1"}]}"""),
            ("tts.eu.mihu.ai", "/v1/voices") => FixtureHost.Json("""{"data":[{"id":"alp","name":"Alp"}]}"""),
            ("tts.tr.mihu.ai", "/v1/voices") => FixtureHost.Json("""{"data":[{"id":"custom-a","name":"Custom A"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var catalog = await GatewayTests.Success(anonymous);
        Assert.Contains("deprocess/llama3.2-3b", catalog);
        Assert.Contains("deprocess/transcription", catalog);
        Assert.Contains("deprocess/embedding", catalog);
        Assert.DoesNotContain("mihuai/", catalog);
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests).Headers.Keys);

        using var ttsTr = await host.GetAsync("/v1/models", DePro, Mihu, Turkey);
        var models = JsonNode.Parse(await GatewayTests.Success(ttsTr))!["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Contains("deprocess/ft:qwen3-8b:personal", models.Keys);
        Assert.Equal(32768, (int)models["deprocess/llama3.2-3b"]!["context_window"]!);
        Assert.Equal("transcription", (string?)models["mihuai/umay"]!["type"]);
        Assert.Equal("speech", (string?)models["mihuai/mihu-ses-v1"]!["type"]);
        Assert.Equal("voice", (string?)models["mihuai/mihu-ses-v1/custom-a"]!["tags"]![0]);
        Assert.DoesNotContain("mihuai/umay-stream", models.Keys);
        using var ttsEu = await host.GetAsync("/v1/models", Mihu, Europe);
        var other = await GatewayTests.Success(ttsEu);
        Assert.Contains("mihuai/mihu-ses-v1/alp", other);
        Assert.DoesNotContain("custom-a", other);
        Assert.All(host.Requests.Where(r => r.Host.EndsWith(".mihu.ai", StringComparison.Ordinal)), r => Assert.Equal("Bearer mihu-fixture", r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"Hi"}],"stream":true,"stream_options":{"include_usage":true}}""")]
    [InlineData("/api/chat", """{"messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""")]
    public async Task DeProcess_streams_the_single_completed_chat_call_through_each_contract(string path, string body)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/chat/completions" => Accepted("""{"id":"chat-1","status":"queued","poll":"https://not-the-provider.example/"}"""),
            "/v1/jobs/chat-1" => FixtureHost.Json("""{"id":"chat-1","status":"done","output":{"id":"completion-1","model":"llama3.2-3b","choices":[{"index":0,"message":{"role":"assistant","content":"Entire answer"},"finish_reason":"length"}]},"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5},"depro":{"node":"Rig 4","charge_usd":0.01}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var request = JsonNode.Parse(body)!;
        request["model"] = "deprocess/llama3.2-3b";
        using var reply = await host.PostAsync(path, request.ToJsonString(), DePro);
        Assert.Equal("text/event-stream", reply.Content.Headers.ContentType?.MediaType);
        var result = await GatewayTests.Success(reply);
        Assert.Contains("Entire answer", result);
        Assert.Contains("length", result);
        Assert.DoesNotContain("queued", result);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("llama3.2-3b", (string?)sent.Body!["model"]);
        Assert.Null(sent.Body["stream"]);
        Assert.Null(sent.Body["stream_options"]);
        Assert.All(host.Requests, r => { Assert.Equal("api.deprocess.ai", r.Host); Assert.Equal("Bearer dpc-fixture", r.Headers["Authorization"]); });
    }

    [Fact]
    public async Task DeProcess_returns_completed_embeddings_and_URL_subtitles()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => Accepted("""{"id":"embed-1","status":"queued"}"""),
            "/v1/jobs/embed-1" => FixtureHost.Json("""{"id":"embed-1","status":"done","data":[{"object":"embedding","index":0,"embedding":[0.125,0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1}}"""),
            Audio => Accepted("""{"id":"audio-1","status":"queued"}"""),
            "/v1/jobs/audio-1?format=vtt" => new(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nDone", Encoding.UTF8, "text/vtt") },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embeddings = await host.PostAsync("/v1/embeddings", """{"model":"deprocess/embedding","input":"test"}""", DePro);
        var vectors = JsonNode.Parse(await GatewayTests.Success(embeddings))!;
        Assert.Equal(0.125, (double)vectors["data"]![0]!["embedding"]![0]!);
        Assert.Null(vectors["status"]);
        using var transcript = await host.PostAsync(Audio, """{"model":"deprocess/transcription","url":"https://files.example.test/clip.mp3","async":true,"response_format":"vtt"}""", DePro);
        Assert.Equal(HttpStatusCode.OK, transcript.StatusCode);
        Assert.Equal("text/vtt", transcript.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("WEBVTT", await transcript.Content.ReadAsStringAsync());
        var upload = Assert.Single(host.Requests, r => r.Path == Audio);
        Assert.True((bool)upload.Body!["async"]!);
        Assert.Null(upload.Body["model"]);
    }

    [Fact]
    public async Task Mihu_forwards_voice_and_native_speech_SSE_and_resolves_webhook_job_to_transcript()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => SpeechEvents(),
            Audio => Accepted("""{"id":"6f1d2c3b-9a4e-4b7c-8d2f-1e0a5b9c7d36","status":"queued"}"""),
            "/v1/audio/transcriptions/6f1d2c3b-9a4e-4b7c-8d2f-1e0a5b9c7d36" => FixtureHost.Json(
                """{"status":"completed","result":{"text":"Done","language":"tr","duration":1.25,"segments":[{"speaker":"S1","text":"Done","start":0,"end":1.25}]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"mihuai/mihu-ses-v1/alp","input":"Hi","voice":"ignored-default","stream_format":"sse","normalize":false,"pronunciations":false}""", Mihu, Turkey);
        Assert.Equal("text/event-stream", speech.Content.Headers.ContentType?.MediaType);
        Assert.Contains("speech.audio.done", await GatewayTests.Success(speech));
        Assert.Equal("24000", Assert.Single(speech.Headers.GetValues("X-Sample-Rate")));
        var tts = Assert.Single(host.Requests);
        Assert.Equal("tts.tr.mihu.ai", tts.Host);
        Assert.Equal("mihu-ses-v1", (string?)tts.Body!["model"]);
        Assert.Equal("alp", (string?)tts.Body["voice"]);
        Assert.False((bool)tts.Body["normalize"]!);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("mihuai/umay"), "model");
        form.Add(new StringContent("https://files.example.test/audio.wav"), "file_url");
        form.Add(new StringContent("https://callback.example.test/finished"), "webhook_url");
        form.Add(new StringContent("true"), "diarize");
        using var transcript = await host.PostFormAsync(Audio, form, Mihu, Europe);
        var result = JsonNode.Parse(await GatewayTests.Success(transcript))!;
        Assert.Equal("Done", (string?)result["text"]);
        Assert.Equal("S1", (string?)result["segments"]![0]!["speaker"]);
        Assert.Null(result["status"]);
        Assert.All(host.Requests.Where(r => r.Path.StartsWith(Audio, StringComparison.Ordinal)), r => Assert.Equal("stt.eu.mihu.ai", r.Host));
    }

    [Theory]
    [InlineData("failed", HttpStatusCode.BadGateway)]
    [InlineData("expired", HttpStatusCode.Gone)]
    public async Task Poll_errors_do_not_return_pending_transcripts(string state, HttpStatusCode status)
    {
        await using var host = await Start(request => request.Path == Audio ? Accepted("""{"id":"job-1","status":"queued"}""")
            : state == "failed" ? FixtureHost.Json("""{"status":"failed","error":{"message":"Audio could not be decoded"}}""")
            : FixtureHost.Json("""{"error":{"message":"Deleted"}}""", HttpStatusCode.Gone));
        using var response = await host.PostAsync(Audio, """{"model":"deprocess/transcription","url":"https://files.example.test/clip.mp3","async":true}""", DePro);
        Assert.Equal(status, response.StatusCode);
        Assert.DoesNotContain("queued", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task A_cancelled_client_does_not_keep_polling_or_resubmit()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Assert.Equal(Audio, request.Path);
            var accepted = Accepted("""{"id":"job-1","status":"queued"}""");
            accepted.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            submitted.SetResult();
            return accepted;
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Audio)
        {
            Content = new StringContent("""{"model":"deprocess/transcription","url":"https://files.example.test/clip.mp3","async":true}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(DePro.Item1, DePro.Item2);
        using var cancellation = new CancellationTokenSource();
        var send = host.Client.SendAsync(request, cancellation.Token);
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Audio_Chat_preserves_native_media_settings_and_MCP_tool_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            Audio => FixtureHost.Json("""{"text":"Complete transcript","duration_seconds":1.25,"depro":{"node":"Rig 4"}}"""),
            "/v1/audio/speech" => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var transcription = await host.PostAsync("/api/chat", """
            {"model":"deprocess/transcription","messages":[{"id":"m1","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],"providerMetadata":{"deprocess":{"language":"en","response_format":"verbose_json"}}}
            """, DePro);
        var transcript = await GatewayTests.Success(transcription);
        Assert.Contains("transcribe_audio", transcript);
        Assert.Contains("Complete transcript", transcript);
        Assert.Contains("Rig 4", transcript);
        Assert.Contains("verbose_json", host.Requests.First().RawBody);

        using var speech = await host.PostAsync("/api/chat", """
            {"model":"mihuai/mihu-ses-v1/alp","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"Hello"}]}],"providerMetadata":{"mihuai":{"normalize":false,"response_format":"wav"}}}
            """, Mihu, Europe);
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("synthesize_speech", audio);
        Assert.Contains("audio/wav", audio);
        Assert.Contains("AQID", audio);
        var outbound = Assert.Single(host.Requests, r => r.Path == "/v1/audio/speech");
        Assert.Equal("alp", (string?)outbound.Body!["voice"]);
        Assert.False((bool)outbound.Body["normalize"]!);
    }

    private static HttpResponseMessage Accepted(string body)
    {
        var response = FixtureHost.Json(body, HttpStatusCode.Accepted);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage SpeechEvents()
    {
        var response = FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID"}""", """{"type":"speech.audio.done"}""");
        response.Headers.Add("X-Sample-Rate", "24000");
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddDeProcess().AddMihuAI(),
            configureHost: builder => builder.Configuration["Providers:deprocess:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["deprocess", "mihuai-stt", "mihuai-tts"]);
}
