using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.StrikeAI;
using Streaik.Providers.TencentHunyuan;
using Streaik.Providers.Zoom;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class TencentHunyuanStrikeAIZoomTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string TencentHost = "api.hunyuan.cloud.tencent.com", StrikeHost = "strike-ai.eu", ZoomHost = "api.zoom.us";
    private const string ZoomPrefix = "/v2/aiservices/";
    private static readonly (string, string) Tencent = ("X-TencentHunyuan-Key", "tencent-fixture"),
        Strike = ("X-StrikeAI-Key", "strike-fixture"), Zoom = ("X-Zoom-Key", "zoom-fixture");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Models_keep_native_ids_and_capability_types(bool bare)
    {
        const string tencent = """[{"id":"vendor/Model","created":42,"owned_by":"vendor"}]""";
        await using var host = await Start(request => request.Host switch
        {
            TencentHost => FixtureHost.Json(bare ? tencent : "{\"data\":" + tencent + "}"),
            StrikeHost => FixtureHost.Json("""{"data":[{"id":"strike-1","max_context_tokens":8192}]}"""),
            _ => throw new InvalidOperationException("Zoom uses a static catalog.")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("zoom/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Tencent, Strike, Zoom);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)models["tencenthunyuan/vendor/Model"]!["type"]);
        Assert.Equal(42, (int?)models["tencenthunyuan/vendor/Model"]!["created"]);
        Assert.Equal("decision", (string?)models["strikeai/strike-1"]!["type"]);
        Assert.Equal(8192, (int?)models["strikeai/strike-1"]!["context_window"]);
        Assert.Equal("language", (string?)models["zoom/summarizer"]!["type"]);
        Assert.Equal("decision", (string?)models["zoom/zoom-decisions-pro"]!["type"]);
        Assert.Equal("transcription", (string?)models["zoom/zoom-scribe-multilingual"]!["type"]);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, sent => Assert.Equal("/v1/models", sent.Path));
        Assert.Equal("Bearer " + Tencent.Item2, host.Requests.Single(sent => sent.Host == TencentHost).Headers["Authorization"]);
        Assert.Equal("Bearer " + Strike.Item2, host.Requests.Single(sent => sent.Host == StrikeHost).Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task Tencent_uses_one_native_transport_and_preserves_extension_data(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var turn = GatewayTests.Request(route, "tencenthunyuan/vendor/Model", stream);
        SetChatOptions(turn, route, "tencenthunyuan", """{"opaque":{"values":[false,7,null]},"model":"shadow","stream":false,"authorization":"shadow"}""");
        using var response = await host.PostAsync(route, turn.ToJsonString(), Tencent, Zoom);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((TencentHost, Chat), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Tencent.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(Zoom.Item1));
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[false,7,null]"""), sent.Body["opaque"]!["values"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["tencenthunyuan"]);
    }

    [Fact]
    public async Task Tencent_responses_bridge_carries_inline_image_parts()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"tencenthunyuan/vendor/vision","input":[{"role":"user","content":[{"type":"input_text","text":"Describe"},
             {"type":"input_image","image_url":"data:image/png;base64,AQID","detail":"auto"}]}]}
            """, Tencent);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((TencentHost, Chat), (sent.Host, sent.Path));
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body!["messages"]![0]!["content"]![1]!["image_url"]!["url"]);
    }

    [Fact]
    public async Task StrikeAI_preserves_native_confidence_distributions_and_payloads_on_both_routes()
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal((StrikeHost, "/v1/systemone"), (sent.Host, sent.Path));
            Assert.Equal("Bearer " + Strike.Item2, sent.Headers["Authorization"]);
            Assert.Equal("strike-1", (string?)sent.Body!["model"]);
            Assert.Null(sent.Body["options"]!["authorization"]);
            var native = sent.Body["questions"]!.AsObject();
            var answers = new JsonObject();
            foreach (var (id, value) in native)
            {
                var type = (string)value!["type"]!;
                var answer = type switch
                {
                    "noul" => JsonNode.Parse("""{"type":"noul","noul":0.8}""")!,
                    "score" => JsonNode.Parse("""{"type":"score","confidence":0.63,"score":0.75,"probabilities":{"0":0.25,"1":0.75}}""")!,
                    _ => Choice(value["criteria"]!.AsObject().Select(pair => pair.Key).ToArray())
                };
                answers[id] = answer;
            }
            return FixtureHost.Json(new JsonObject { ["id"] = "strike-id", ["model"] = "strike-1", ["answers"] = answers,
                ["usage"] = JsonNode.Parse("""{"input_tokens":8,"output_tokens":3}"""), ["trace"] = JsonNode.Parse("""{"values":[7,null]}"""),
                ["authorization"] = Strike.Item2 }.ToJsonString());
        });
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"strikeai/strike-1","state":[{"type":"text","text":"Review"}],"questions":{"is_valid":{"type":"boolean","instructions":"Decide"}},
             "providerOptions":{"strikeai":{"model":"shadow","authorization":"shadow","return_raw_probabilities":false,"future":{"a":[null,3]}}}}
            """, Strike);
        var sdkBody = await Body(sdk);
        Assert.Equal(0.8, (double?)sdkBody["answers"]!["is_valid"]!["probability"]);
        Assert.False((bool?)host.Requests.First().Body!["options"]!["return_raw_probabilities"]);
        Assert.Equal(3, (int?)host.Requests.First().Body!["options"]!["future"]!["a"]![1]);
        Assert.DoesNotContain(Strike.Item2, sdkBody.ToJsonString());
        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"strikeai/strike-1","input":"Review","questions":[
               {"name":"pick","type":"choice","instructions":"Pick","choices":[{"value":true},{"value":"no"}]},
               {"name":"rate","type":"score","instructions":"Rate","levels":[{"label":"low"},{"label":"high"}]}]}
            """, Strike);
        var body = await Body(native);
        Assert.True((bool?)body["answers"]![0]!["choice"]);
        Assert.Equal(0.55, (double?)body["answers"]![0]!["confidence"]);
        Assert.Equal(0.63, (double?)body["answers"]![1]!["confidence"]);
        Assert.Equal(0.75, (double?)body["answers"]![1]!["score"]);
        Assert.Equal(11, (int?)body["usage"]!["total_tokens"]);
        Assert.Equal(7, (int?)body["providerMetadata"]!["strikeai"]!["trace"]!["values"]![0]);
        Assert.True((bool?)host.Requests.Last().Body!["options"]!["return_raw_probabilities"]);

        static JsonObject Choice(string[] keys) => new() { ["type"] = "choice", ["choice"] = keys[0], ["confidence"] = 0.55,
            ["probabilities"] = new JsonObject { [keys[0]] = 0.7, [keys[1]] = 0.3 } };
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task Zoom_summarizer_bridges_a_buffered_result_and_keeps_character_usage(string route, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"request_id":"summary-id","model":"zoom-summarizer","task":"recap","result":{"recap":"Buffered recap"},
             "usage":{"unit_type":"characters","input_units":200,"output_units":14},"trace":{"values":[null,7]},"authorization":"zoom-fixture"}
            """));
        var turn = GatewayTests.Request(route, "zoom/summarizer", stream);
        SetChatOptions(turn, route, "zoom", """{"task":"recap","reference_id":"abc","native_extension":{"a":[true,null]},"input":"shadow","model":"shadow","authorization":"shadow"}""");
        using var response = await host.PostAsync(route, turn.ToJsonString(), Zoom);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Buffered recap", wire);
        Assert.Contains("characters", wire);
        Assert.DoesNotContain(Zoom.Item2, wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((ZoomHost, ZoomPrefix + "summarizer/summarize"), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Zoom.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Stream);
        Assert.Equal("abc", (string?)sent.Body!["reference_id"]);
        Assert.NotEqual("shadow", (string?)sent.Body["input"]!["text"]);
        Assert.Equal("recap", (string?)sent.Body["config"]!["task"]);
        Assert.True((bool?)sent.Body["config"]!["native_extension"]!["a"]![0]);
        Assert.Null(sent.Body["config"]!["authorization"]);
    }

    [Fact]
    public async Task Zoom_scribe_preserves_raw_sdk_metadata_and_maps_openai_verbose_and_buffered_sse()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"request_id":"scribe-id","model":"zoom-scribe-en","duration_sec":1.25,"result":{"text_display":"Hello",
             "language":"en","segments":[{"text":"Hello","start":0.1,"end":1.25,"speaker":"A","words":[{"word":"Hello","start":0.1,"end":1.2}]}]},
             "trace":{"payload":[null,4]}}
            """));
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"zoom/zoom-scribe-en","audio":"data:audio/wav;base64,AQID","mediaType":"audio/wav",
             "providerOptions":{"zoom":{"vocabulary":{"phrases":["test"]},"diarization":true,"future":{"a":[1,null]}}}}
            """, Zoom);
        var sdkBody = await Body(sdk);
        Assert.Equal("Hello", (string?)sdkBody["text"]);
        Assert.Equal("A", (string?)sdkBody["providerMetadata"]!["zoom"]!["result"]!["segments"]![0]!["speaker"]);
        var request = Assert.Single(host.Requests);
        Assert.Equal("AQID", (string?)request.Body!["file"]);
        Assert.Equal("zoom-scribe-en", (string?)request.Body["config"]!["model"]);
        Assert.Equal("test", (string?)request.Body["config"]!["vocabulary"]!["phrases"]![0]);
        Assert.True((bool?)request.Body["config"]!["diarization"]);
        Assert.Equal(1, (int?)request.Body["config"]!["future"]!["a"]![0]);

        using var verboseForm = Form("verbose_json", stream: false);
        verboseForm.Add(new StringContent("word"), "timestamp_granularities[]");
        using var verbose = await host.PostFormAsync("/v1/audio/transcriptions", verboseForm, Zoom);
        var body = await Body(verbose);
        Assert.Equal("Hello", (string?)body["words"]![0]!["word"]);
        Assert.Equal(1.25, (double?)body["usage"]!["seconds"]);
        Assert.True((bool?)host.Requests.Last().Body!["config"]!["word_time_offsets"]);
        using var streamForm = Form("json", stream: true);
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", streamForm, Zoom);
        var stream = await GatewayTests.Success(streamed);
        Assert.Contains("transcript.text.delta", stream);
        Assert.Contains("transcript.text.done", stream);
        Assert.Contains("providerMetadata", stream);
        Assert.All(host.Requests, sent =>
        {
            Assert.Equal((ZoomHost, ZoomPrefix + "scribe/transcribe"), (sent.Host, sent.Path));
            Assert.Equal("Bearer " + Zoom.Item2, sent.Headers["Authorization"]);
            Assert.False(sent.Stream);
        });

        static MultipartFormDataContent Form(string format, bool stream)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(file, "file", "audio.wav");
            form.Add(new StringContent("zoom/scribe"), "model");
            form.Add(new StringContent(format), "response_format");
            form.Add(new StringContent(stream ? "true" : "false"), "stream");
            return form;
        }
    }

    [Fact]
    public async Task Zoom_decisions_require_explicit_image_opt_in_and_keep_ordered_refusals()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"request_id":"zd","model":"zoom-decisions","answers":[{"name":"question-0","type":"predicate","probability":0.9},
             {"name":"question-1","type":"refusal","vendor_reason":{"values":[true,null]}}],
             "usage":{"unit_type":"tokens","input_units":10,"output_units":2,"details":{"cached_input_tokens":3}}}
            """));
        const string query = """
            {"model":"zoom/zoom-decisions","input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "questions":[{"type":"predicate","instructions":"Valid?"},{"type":"predicate","instructions":"Readable?"}]}
            """;
        using var rejected = await host.PostAsync("/v1/decisions", query, Zoom);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Empty(host.Requests);
        var request = JsonNode.Parse(query)!;
        request["providerOptions"] = JsonNode.Parse("""{"zoom":{"enable_image_input":true,"trace":{"values":[null,3]},"model":"elsewhere","authorization":"spoof"}}""");
        using var accepted = await host.PostAsync("/v1/decisions", request.ToJsonString(), Zoom, Strike);
        var body = await Body(accepted);
        Assert.Equal(0.9, (double?)body["answers"]![0]!["probability"]);
        Assert.Equal("refusal", (string?)body["answers"]![1]!["type"]);
        Assert.Equal(0, (int?)body["usage"]!["output_tokens"]);
        Assert.Equal(3, (int?)body["usage"]!["input_tokens_details"]!["cached_tokens"]);
        Assert.True((bool?)body["providerMetadata"]!["zoom"]!["answers"]![1]!["vendor_reason"]!["values"]![0]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((ZoomHost, ZoomPrefix + "decisions/decide"), (sent.Host, sent.Path));
        Assert.Equal(Zoom.Item2, sent.Headers["x-api-key"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.False(sent.Headers.ContainsKey(Strike.Item1));
        Assert.Equal("zoom-decisions", (string?)sent.Body!["model"]);
        Assert.Equal(3, (int?)sent.Body["trace"]!["values"]![1]);
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task Zoom_sdk_decisions_keep_typed_answers_and_native_score_distribution()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"request_id":"zd","model":"zoom-decisions-pro","answers":[
             {"name":"category","type":"choice","choice":"a","confidence":0.6,"probabilities":[{"value":"a","probability":0.8},{"value":"b","probability":0.2}]},
             {"name":"rating","type":"score","score":1.25,"probabilities":[{"label":"0","value":0.0,"probability":0.25},
              {"label":"1","value":1.0,"probability":0.25},{"label":"2","value":2.0,"probability":0.5}]}],
             "usage":{"unit_type":"tokens","input_units":10,"output_units":2}}
            """));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"zoom/zoom-decisions-pro","state":[{"type":"text","text":"Classify this."}],"questions":{
              "category":{"type":"choice","instructions":"Pick","criteria":{"a":"A","b":"B"}},
              "rating":{"type":"score","instructions":"Rate","criteria":["Low","Medium","High"]}},
              "providerOptions":{"zoom":{"reference_id":"sdk-ref","future":[null,4]}}}
            """, Zoom);
        var body = await Body(response);
        Assert.Equal("a", (string?)body["answers"]!["category"]!["choice"]);
        Assert.Equal(1.25, (double?)body["answers"]!["rating"]!["score"]);
        Assert.Equal(0.5, (double?)body["answers"]!["rating"]!["probabilities"]!["2"]);
        Assert.Equal(0.6, (double?)body["providerMetadata"]!["zoom"]!["answers"]![0]!["confidence"]);
        Assert.Equal("zd", (string?)body["response"]!["id"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("sdk-ref", (string?)sent.Body!["reference_id"]);
        Assert.Equal(4, (int?)sent.Body["future"]![1]);
        Assert.Equal("Classify this.", (string?)sent.Body["input"]![0]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task Cancelling_a_buffered_summary_cancels_the_upstream_call()
    {
        var handler = new PendingSummary();
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials>(new ZoomCredentials());
        services.AddZoom().AddHttpClient("zoom").ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IChatCompletionsProvider>("zoom");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var updates = provider.StreamChatAsync(new() { Model = "summarizer", Messages = [new() { Role = "user", Content = "Transcript" }] },
            new Dictionary<string, string>(), cancellation.Token).GetAsyncEnumerator();
        var move = updates.MoveNextAsync().AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move);
        Assert.True(handler.Token.IsCancellationRequested);
    }

    private sealed class ZoomCredentials : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => providerId == "zoom" ? Zoom.Item2 : null;
    }

    private sealed class PendingSummary : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Token = ct;
            Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected cancellation.");
        }
    }

    private static void SetChatOptions(JsonObject turn, string route, string provider, string options)
    {
        if (route == Vercel) turn["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else turn[provider] = JsonNode.Parse(options);
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddTencentHunyuan().AddStrikeAI().AddZoom().AddStreaikReferences(),
            additionalHttpClients: ["tencenthunyuan", "strikeai", "zoom"]);
}
