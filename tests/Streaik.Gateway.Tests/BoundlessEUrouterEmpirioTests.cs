using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Boundless;
using Streaik.Providers.EmpirioLabsAI;
using Streaik.Providers.EUrouter;

namespace Streaik.Gateway.Tests;

public sealed class BoundlessEUrouterEmpirioTests
{
    private static readonly (string, string) Boundless = ("X-Boundless-Key", "fixture-boundless");
    private static readonly (string, string) EU = ("X-EUrouter-Key", "fixture-eurouter");
    private static readonly (string, string) Empirio = ("X-EmpirioLabsAI-Key", "fixture-empirio");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";

    [Fact]
    public async Task Discovery_exposes_credentials_scoped_decisions_router_offers_and_manus()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.inference.boundless.network" => FixtureHost.Json("""{"data":[{"id":"convaiinnovations/laya","context_length":1234},{"id":"vendor/text"}]}"""),
            "api.eurouter.ai" => FixtureHost.Json("""{"data":[{"id":"family/model","name":"Test","providers":[{"slug":"eu"},{"slug":"eu2"}],"pricing":{"prompt":"0.000001","completion":"0.000002"}}]}"""),
            "api.empiriolabs.ai" => FixtureHost.Json("""{"data":[{"id":"family/model","display_name":"Empirio fixture"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var uncredentialed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(uncredentialed);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Boundless, EU, Empirio);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("decision", (string?)models["boundless/convaiinnovations/laya"]!["type"]);
        Assert.Equal(1234, (int?)models["boundless/convaiinnovations/laya"]!["context_window"]);
        Assert.Equal("eu", (string?)models["eurouter/eu/family/model"]!["owned_by"]);
        Assert.Contains("eurouter/eu2/family/model", models.Keys);
        Assert.Equal("Empirio fixture", (string?)models["empiriolabsai/family/model"]!["name"]);
        Assert.Contains("empiriolabsai/manus", models.Keys);
        Assert.All(host.Requests, item => Assert.Equal("GET", item.Method));
    }

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData(Chat, Chat, true)]
    [InlineData(Responses, Responses, false)]
    [InlineData(Responses, Responses, true)]
    [InlineData(Messages, Messages, false)]
    [InlineData(Messages, Messages, true)]
    [InlineData(Vercel, Chat, true)]
    public async Task Boundless_uses_native_surfaces_and_scoped_extensions(string ingress, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var request = Turn(ingress, "boundless/vendor/Model", stream);
        var options = JsonNode.Parse("""{"trace":{"values":[1,null]},"model":"ignored","stream":false,"authorization":"fake"}""");
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { ["boundless"] = options };
        else request["boundless"] = options;
        using var response = await host.PostAsync(ingress, request.ToJsonString(), Boundless, EU);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress != Vercel && (!stream || ingress != Messages)) Assert.Contains("future_response", wire);
        var observed = Assert.Single(host.Requests);
        Assert.Equal(upstream, observed.Path);
        Assert.Equal("vendor/Model", (string?)observed.Body!["model"]);
        Assert.Equal(stream, observed.Stream);
        Assert.Equal(1, (int?)observed.Body["trace"]!["values"]![0]);
        Assert.Null(observed.Body["authorization"]);
        Assert.False(observed.Headers.ContainsKey(EU.Item1));
        if (ingress == Messages) Assert.Equal("2023-06-01", observed.Headers["anthropic-version"]);
        Bearer(observed, Boundless);
    }

    [Fact]
    public async Task Boundless_system_one_maps_native_and_sdk_questions_without_losing_vendor_fields()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/systemone", request.Path);
            Assert.Equal("convaiinnovations/laya", (string?)request.Body!["model"]);
            Assert.Equal("Review this", (string?)request.Body["state"]);
            var answers = new JsonObject();
            foreach (var (id, question) in request.Body["questions"]!.AsObject())
                answers[id] = JsonNode.Parse((string?)question!["type"] switch
                {
                    "noul" => """{"type":"noul","noul":0.8}""",
                    "choice" => """{"type":"choice","choice":"option-0","confidence":0.9,"probabilities":{"option-0":0.9,"option-1":0.1}}""",
                    _ => """{"type":"score","score":0.5,"confidence":0.6,"probabilities":{"0":0.5,"1":0.5,"2":0}}"""
                });
            return FixtureHost.Json(new JsonObject { ["answers"] = answers, ["usage"] = JsonNode.Parse("""{"input_tokens":7,"output_tokens":3}"""),
                ["trace"] = JsonNode.Parse("""{"opaque":[1,null]}"""), ["authorization"] = Boundless.Item2 }.ToJsonString());
        });
        const string model = "boundless/convaiinnovations/laya";
        using var native = await host.PostAsync("/v1/decisions", $$"""
            {"model":"{{model}}","input":"Review this","questions":[{"name":"p","type":"predicate","instructions":"Question"},
             {"name":"c","type":"choice","instructions":"Choice","choices":[{"value":"yes"},{"value":"no"}]},
             {"name":"s","type":"score","instructions":"Score","levels":[{"label":"low"},{"label":"medium"},{"label":"high"}]}]}
            """, Boundless);
        var nativeResult = await Json(native);
        Assert.Equal(10, (int?)nativeResult["usage"]!["total_tokens"]);
        Assert.Equal("yes", (string?)nativeResult["answers"]![1]!["choice"]);
        Assert.Equal(0.25, (double?)nativeResult["answers"]![2]!["score"]);
        var raw = nativeResult["providerMetadata"]!["boundless"]!;
        Assert.Equal(1, (int?)raw["trace"]!["opaque"]![0]);
        Assert.DoesNotContain(Boundless.Item2, nativeResult.ToJsonString());
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"boundless/convaiinnovations/laya","state":[{"type":"text","text":"Review this"}],"questions":{"flag":{"type":"boolean","instructions":"Question"}},
             "providerOptions":{"boundless":{"model":"ignored","trace":{"mode":true}}}}
            """, Boundless);
        Assert.Equal(0.8, (double?)(await Json(sdk))["answers"]!["flag"]!["probability"]);
        Assert.True((bool?)host.Requests.Last().Body!["trace"]!["mode"]);
        using var unsupported = await host.PostAsync("/v1/decisions", $$"""
            {"model":"{{model}}","input":"Review this","safety_identifier":"opaque","questions":[{"type":"predicate","instructions":"Question"}]}
            """, Boundless);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Vercel, "openai", Responses)]
    [InlineData(Messages, "openai", Responses)]
    [InlineData(Vercel, "vendor", Chat)]
    [InlineData(Messages, "vendor", Chat)]
    public async Task EUrouter_routes_translated_turns_using_catalog_endpoints(string ingress, string slug, string upstream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"native/model","providers":[{"slug":"openai"}],"supported_api_endpoints":["responses"]},
                         {"id":"native/model2","providers":[{"slug":"vendor"}],"supported_api_endpoints":["chat/completions"]}]}
                """),
            _ => FixtureHost.Reply(request with { Path = request.Path[4..] })
        });
        var model = $"{slug}/native/{(slug == "openai" ? "model" : "model2")}";
        using var response = await host.PostAsync(ingress, Turn(ingress, "eurouter/" + model, true).ToJsonString(), EU);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Equal(new[] { "/api/v1/models", "/api" + upstream }, host.Requests.Select(request => request.Path));
        Assert.Equal(model, (string?)host.Requests.Last().Body!["model"]);
    }

    [Fact]
    public async Task EUrouter_reported_cost_raw_embeddings_and_rerank_usage_are_preserved()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/chat/completions" => FixtureHost.Json("""
                {"id":"t","model":"native","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5,"cost":"0.02","trace":7}}
                """),
            "/api/v1/embeddings" => FixtureHost.Json("""
                {"model":"embed","data":[{"object":"embedding","embedding":[0.1,0.2],"index":0}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"values":[1,null]}}
                """),
            "/api/v1/rerank" => FixtureHost.Json("""{"id":"rr","results":[{"index":0,"relevance_score":0.2},{"index":1,"relevance_score":0.9}],"usage":{"cost":"0.01"},"future":true}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync(Chat, Turn(Chat, "eurouter/native", false).ToJsonString(), EU);
        var turn = await Json(chat);
        Assert.Equal(0.02m, (decimal?)turn["metadata"]!["gateway"]!["cost"]);
        Assert.Equal(7, (int?)turn["usage"]!["trace"]);
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"eurouter/embed","values":["text"],"providerOptions":{"eurouter":{"dimensions":2,"input":"fake"}}}
            """, EU);
        Assert.Equal(1, (int?)(await Json(embedding))["response"]!["body"]!["trace"]!["values"]![0]);
        using var ranking = await host.PostAsync("/api/rerank", """
            {"model":"eurouter/rank","query":"q","documents":{"type":"text","values":["a","b"]},"topN":1,
             "providerOptions":{"eurouter":{"model":"fake","top_n":2,"extra":[true,null]}}}
            """, EU);
        var result = await Json(ranking);
        Assert.Equal(1, (int?)Assert.Single(result["ranking"]!.AsArray())!["index"]);
        Assert.True((bool?)result["providerMetadata"]!["eurouter"]!["future"]);
        Assert.Equal(0.01m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(1, (int?)host.Requests.Last().Body!["top_n"]);
    }

    [Fact]
    public async Task EUrouter_speech_and_transcription_use_provider_wire_formats_and_stream_events()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/audio/speech" => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID"}""",
                """{"type":"speech.audio.done","usage":{"input_tokens":1,"output_tokens":2},"trace":[1,null]}"""),
            "/api/v1/audio/transcriptions" when request.Stream => FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello","trace":true}""",
                """{"type":"transcript.text.done","text":"hello","trace":{"done":true}}"""),
            "/api/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"hello","language":"en","duration":1,"segments":[{"text":"hello","start":0,"end":1}],"trace":7}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"eurouter/tts","input":"hello","response_format":"wav","stream_format":"sse"}""", EU);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        Assert.Equal("sse", (string?)host.Requests.First().Body!["stream_format"]);
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"eurouter/whisper","audio":"AQID","mediaType":"audio/wav"}""", EU);
        Assert.Equal(7, (int?)(await Json(transcript))["providerMetadata"]!["eurouter"]!["trace"]);
        using var sse = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"eurouter/whisper","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true}
            """, EU);
        var wire = await GatewayTests.Success(sse);
        Assert.Contains("hello", wire);
        Assert.Contains("trace", wire);
        Assert.Equal("AQID", (string?)host.Requests.Last().Body!["input_audio"]!["data"]);
        Assert.Equal("wav", (string?)host.Requests.Last().Body!["input_audio"]!["format"]);
    }

    [Fact]
    public async Task EUrouter_native_transcription_adapts_a_buffered_stream_fallback()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/audio/transcriptions", request.Path);
            Assert.Equal("AQID", (string?)request.Body!["input_audio"]!["data"]);
            Assert.Equal("wav", (string?)request.Body["input_audio"]!["format"]);
            Assert.True((bool?)request.Body["stream"]);
            Assert.Equal(0.2, (double?)request.Body["temperature"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Json("""{"text":"batch fallback","trace":[1,null],"key":"fixture-eurouter"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("eurouter/whisper"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("0.2"), "temperature");
        form.Add(new StringContent("""{"authorization":"ignored"}"""), "eurouter");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, EU);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("trace", wire);
        Assert.DoesNotContain(EU.Item2, wire);
    }

    [Fact]
    public async Task Empirio_jobs_use_owned_fields_and_download_assets_without_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json("""{"job_id":"img_1","status":"queued"}"""),
            "/v1/jobs/img_1" => FixtureHost.Json("""
                {"status":"completed","output":{"images":[{"url":"https://assets.example/image.png?token=private","revised_prompt":"new"}]},"trace":[1,null],"authorization":"fixture-empirio"}
                """),
            "/image.png?token=private" => Asset(request, "image/png"),
            "/v1/videos/generations" => FixtureHost.Json("""{"job_id":"vid_1","poll_url":"https://api.empiriolabs.ai/v1/jobs/vid_1?poll=1"}"""),
            "/v1/jobs/vid_1?poll=1" => FixtureHost.Json("""{"status":"completed","result":{"video_url":"data:video/mp4;base64,AQID"},"trace":{"done":true}}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"job_id":"stt_1","status":"queued"}"""),
            "/v1/jobs/stt_1" => FixtureHost.Json("""{"status":"succeeded","output":{"text":"ink","language":"en","duration":0.5},"trace":true}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"empiriolabsai/paint","prompt":"repaint","images":[{"image_url":"data:image/png;base64,AQID"}],
             "empiriolabsai":{"model":"fake","num_images":9,"sync":false,"extra":[1,null]}}
            """, Empirio);
        var image = await Json(edit);
        Assert.Equal("AQID", (string?)image["data"]![0]!["b64_json"]);
        Assert.Equal(1, (int?)image["providerMetadata"]!["empiriolabsai"]!["trace"]![0]);
        Assert.DoesNotContain("token=private", image.ToJsonString());
        Assert.DoesNotContain(Empirio.Item2, image.ToJsonString());
        var first = host.Requests.First();
        Assert.Equal("paint", (string?)first.Body!["model"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)first.Body!["image"]![0]);
        Assert.True((bool?)first.Body["sync"]);
        using var video = await host.PostAsync("/api/videos", """{"model":"empiriolabsai/movie","prompt":"hello"}""", Empirio);
        var operation = (string)(await Json(video))["operation"]!;
        using var completed = await host.GetAsync($"/api/videos/{operation}", Empirio);
        var output = await Json(completed);
        Assert.Equal("AQID", (string?)output["videos"]![0]!["data"]);
        Assert.True((bool?)output["providerMetadata"]!["empiriolabsai"]!["trace"]!["done"]);
        using var stt = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"empiriolabsai/transcribe","audio":"AQID","inputAudioFormat":{"type":"audio/wav"}}
            """, Empirio);
        var wire = await GatewayTests.Success(stt);
        Assert.Contains("ink", wire);
        Assert.Contains("succeeded", wire);
        Assert.Contains("audio.wav", host.Requests.Single(request => request.Path == "/v1/audio/transcriptions").RawBody!);
        Assert.All(host.Requests.Where(request => request.Host == "api.empiriolabs.ai"), request => Bearer(request, Empirio));
    }

    [Fact]
    public async Task Empirio_manus_streams_progress_then_resolves_final_artifacts_and_continues_a_task()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents/run" => FixtureHost.Sse("""{"task_id":"task_8","status":"running","diag":[1,null]}""",
                """{"task_id":"task_8","delta":"draft"}""", """{"task_id":"task_8","status":"completed"}"""),
            "/v1/agents/task_8" => FixtureHost.Json("""
                {"task_id":"task_8","status":"completed","output":"draft completed","artifacts":[{"url":"https://assets.example/note.txt","filename":"note.txt","mime_type":"text/plain"}],"trace":true}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        var request = Turn(Vercel, "empiriolabsai/manus", true);
        request["providerMetadata"] = JsonNode.Parse("""{"empiriolabsai":{"task_id":"task_8","model":"fake","custom":{"x":1}}}""");
        request["messages"]![0]!["parts"]!.AsArray().Add(JsonNode.Parse("""{"type":"file","url":"https://assets.example/source.txt","filename":"source.txt","mediaType":"text/plain"}"""));
        using var response = await host.PostAsync(Vercel, request.ToJsonString(), Empirio);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("empiriolabs_agent_task", wire);
        Assert.Contains("diag", wire);
        Assert.Contains("note.txt", wire);
        Assert.Contains(" completed", wire);
        var sent = host.Requests.First();
        Assert.Equal("manus", (string?)sent.Body!["model"]);
        Assert.Equal("task_8", (string?)sent.Body["task_id"]);
        Assert.Equal("source.txt", (string?)sent.Body["attachments"]![0]!["filename"]);
        Assert.Equal(1, (int?)sent.Body["custom"]!["x"]);
        Assert.Equal(new[] { "/v1/agents/run", "/v1/agents/task_8" }, host.Requests.Select(item => item.Path));
    }

    [Fact]
    public async Task Empirio_manus_stops_an_unfinished_task_when_the_consumer_disconnects()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Bearer(request, Empirio);
            if (request.Path == "/v1/agents/task_9/stop")
            {
                Assert.Equal("POST", request.Method);
                stopped.SetResult();
                return FixtureHost.Json("""{"status":"stopped"}""");
            }
            return request.Path == "/v1/agents/run" ? FixtureHost.Sse("""{"task_id":"task_9","status":"running"}""")
                : FixtureHost.Json("""{"task_id":"task_9","status":"running"}""");
        });
        using var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 }) { BaseAddress = host.Client.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Post, Vercel)
        {
            Content = new StringContent(Turn(Vercel, "empiriolabsai/manus", true).ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation(Empirio.Item1, Empirio.Item2);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token))
        {
            response.EnsureSuccessStatusCode();
            using var body = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            string? line;
            do { line = await body.ReadLineAsync(deadline.Token); }
            while (line is not null && !line.Contains("task_9", StringComparison.Ordinal));
            Assert.NotNull(line);
        }
        await stopped.Task.WaitAsync(deadline.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Empirio_speech_uses_named_audio_events_and_requires_completion(bool complete)
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/audio/speech")
                return FixtureHost.Json("""{"data":[{"b64_json":"AQID","format":"wav"}],"trace":[1,null]}""");
            Assert.Equal("/v1/audio/speech:stream", request.Path);
            Assert.Equal("wav", (string?)request.Body!["output_format"]);
            Assert.Equal("hello", (string?)request.Body["input"]);
            var wire = "event: audio.chunk\ndata: {\"chunk\":\"AQID\"}\n\n";
            if (complete) wire += "event: audio.done\ndata: {\"usage\":{\"input_tokens\":1},\"trace\":7}\n\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(wire, Encoding.UTF8, "text/event-stream") };
        });
        using var buffered = await host.PostAsync("/api/speech", """{"model":"empiriolabsai/tts","text":"hello","outputFormat":"wav"}""", Empirio);
        Assert.Contains("trace", await GatewayTests.Success(buffered));
        using var streamed = await host.PostAsync("/v1/audio/speech", """
            {"model":"empiriolabsai/tts-1-5-mini","input":"hello","response_format":"wav","stream_format":"sse"}
            """, Empirio);
        var response = await GatewayTests.Success(streamed);
        Assert.Contains("AQID", response);
        if (complete) Assert.Contains("speech.audio.done", response);
        else Assert.DoesNotContain("speech.audio.done", response);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddBoundless().AddEUrouter().AddEmpirioLabsAI().AddStreaikReferences(),
            additionalHttpClients: ["boundless", "eurouter", "empiriolabsai", "empiriolabsai-assets"]);

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var request = route switch
        {
            Responses => JsonNode.Parse("""{"input":"hello"}""")!.AsObject(),
            Messages => JsonNode.Parse("""{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""")!.AsObject(),
            Vercel => JsonNode.Parse("""{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""")!.AsObject(),
            _ => JsonNode.Parse("""{"messages":[{"role":"user","content":"hello"}]}""")!.AsObject()
        };
        request["model"] = model;
        if (route != Vercel) request["stream"] = stream;
        return request;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static void Bearer(FixtureHost.UpstreamRequest request, (string, string) credential)
        => Assert.Equal($"Bearer {credential.Item2}", request.Headers.GetValueOrDefault("Authorization"));
    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mediaType)
    {
        Assert.DoesNotContain(request.Headers, header => header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || header.Key.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mediaType) } } };
    }
}
