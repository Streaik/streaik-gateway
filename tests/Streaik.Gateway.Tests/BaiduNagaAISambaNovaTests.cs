using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class BaiduNagaAISambaNovaTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";
    private const string Raw = """{"values":[null,false,0]}""";

    [Fact]
    public async Task Model_discovery_keeps_native_ids_prices_and_agent_and_translation_aliases()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("aistudio.baidu.com", "/llm/lmapi/v3/models") => Json("""{"data":[{"id":"vendor/ernie"}]}"""),
            ("api.naga.ac", "/v1/models") => Json("""
                {"data":[{"id":"vendor/llm","display_name":"Native model","context_window":16000,"pricing":{"per_input_token":0.000001,"per_output_token":0.000002}}]}
                """),
            ("api.sambanova.ai", "/v1/models") => Json("""
                [{"id":"vendor/whisper-large-v3","context_length":128,"max_completion_tokens":64}]
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key("baidu"), Key("nagaai"), Key("sambanova"));
        var models = (await Body(response))["data"]!.AsArray();
        Assert.NotNull(Find("baidu/vendor/ernie"));
        Assert.Equal("Native model", (string?)Find("nagaai/vendor/llm")["name"]);
        Assert.Equal(16000, (int?)Find("nagaai/vendor/llm")["context_window"]);
        Assert.Equal(0.000001m, (decimal?)Find("nagaai/vendor/llm")["pricing"]!["input"]);
        Assert.Equal(64, (int?)Find("sambanova/vendor/whisper-large-v3")["max_tokens"]);
        Assert.Equal("transcription", (string?)Find("sambanova/vendor/whisper-large-v3/translate")["type"]);
        foreach (var id in new[] { "mainagent", "coding", "datascience", "deepresearch", "financialanalysis" })
            Assert.Equal("agent", (string?)Find($"sambanova/agent/{id}")["tags"]![0]);
        Assert.All(host.Requests.Where(request => request.Host == "aistudio.baidu.com"), request => AssertAuth(request, "baidu"));

        JsonNode Find(string model) => Assert.Single(models, item => (string?)item?["id"] == model)!;
    }

    [Theory]
    [InlineData("baidu", Chat)]
    [InlineData("baidu", Responses)]
    [InlineData("baidu", Messages)]
    [InlineData("nagaai", Chat)]
    [InlineData("nagaai", Responses)]
    [InlineData("nagaai", Messages)]
    [InlineData("sambanova", Chat)]
    [InlineData("sambanova", Responses)]
    [InlineData("sambanova", Messages)]
    public async Task Text_protocols_use_the_expected_upstream_and_passthrough(string provider, string route)
    {
        var (domain, upstream) = provider switch
        {
            "baidu" => ("aistudio.baidu.com", "/llm/lmapi/v3/chat/completions"),
            "nagaai" => ("api.naga.ac", route),
            _ => ("api.sambanova.ai", route)
        };
        await using var host = await Start(request => Reply(request with { Path = provider == "baidu" ? Chat : route }));
        var input = new JsonObject { ["model"] = $"{provider}/vendor/llm", [provider] = JsonNode.Parse($$$"""
            {"future":{{{Raw}}},"model":"wrong","authorization":"wrong","stream":true}
            """) };
        if (route == Responses) input["input"] = "hello";
        else input["messages"] = JsonNode.Parse("""[{"role":"user","content":"hello"}]""");
        if (route == Messages) input["max_tokens"] = 64;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal((domain, upstream), (sent.Host, sent.Path));
        AssertAuth(sent, provider);
        Assert.Equal("vendor/llm", (string?)sent.Body!["model"]);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["authorization"]);
        Assert.NotEqual(true, (bool?)sent.Body["stream"]);
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Baidu_vercel_chat_preserves_native_stream_diagnostics()
    {
        await using var host = await Start(_ => Sse(
            """{"id":"chat-1","object":"chat.completion.chunk","model":"vendor/ernie","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":null}]}""",
            """{"id":"chat-1","object":"chat.completion.chunk","model":"vendor/ernie","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"native_trace":{"values":[null,false,0]}}""",
            "[DONE]"));
        using var response = await host.PostAsync(Vercel, $$$$"""
            {"model":"baidu/vendor/ernie","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "providerMetadata":{"baidu":{"future":{{{{Raw}}}},"stream":false}}}
            """, Key("baidu"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_trace", wire);
        Assert.Contains("[DONE]", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/llm/lmapi/v3/chat/completions", sent.Path);
        Assert.True(sent.Stream);
        Assert.True((bool?)sent.Body!["stream"]);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
    }

    [Fact]
    public async Task NagaAI_embeddings_and_image_generation_preserve_native_json()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => Json("""{"object":"list","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"native_trace":{"values":[null,false,0]}}"""),
            "/v1/images/generations" => Json("""{"created":1700000000,"data":[{"b64_json":"AQID","native_item":{"flag":false}}],"native_trace":{"values":[null,false,0]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embedding = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"nagaai/vendor/embed","values":["one"],"providerOptions":{"nagaai":{"future":{{{{Raw}}}},"input":["wrong"]}}}
            """, Key("nagaai"));
        var embed = await Body(embedding);
        Assert.Equal(0.5, (double?)embed["embeddings"]![0]![0]);
        Assert.Equal(Raw, embed["response"]!["body"]!["native_trace"]!.ToJsonString());
        Assert.Equal("one", (string?)host.Requests.First().Body!["input"]![0]);
        Assert.Equal(Raw, host.Requests.First().Body!["future"]!.ToJsonString());

        using var image = await host.PostAsync("/api/images", $$$$"""
            {"model":"nagaai/vendor/gpt-image-1","prompt":"draw","providerOptions":{"nagaai":{"future":{{{{Raw}}}},"output_format":"webp","prompt":"wrong"}}}
            """, Key("nagaai"));
        var art = await Body(image);
        Assert.Equal("data:image/webp;base64,AQID", (string?)art["images"]![0]);
        Assert.Equal(Raw, art["providerMetadata"]!["nagaai"]!["native_trace"]!.ToJsonString());
        Assert.False((bool?)art["providerMetadata"]!["nagaai"]!["data"]![0]!["native_item"]!["flag"]);
        Assert.Equal("draw", (string?)host.Requests.Last().Body!["prompt"]);
        Assert.Equal(Raw, host.Requests.Last().Body!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task NagaAI_edit_and_speech_use_batch_upstream_with_existing_stream_framing()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/edits" => Json("""{"created":1700000000,"data":[{"b64_json":"AQID"}],"future_reply":{"ok":true}}"""),
            "/v1/audio/speech" => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"nagaai/gpt-image-1","prompt":"edit","stream":true,"images":[{"image_url":"data:image/png;base64,AQID"}],
             "mask":{"image_url":"data:image/png;base64,BAUG"},"nagaai":{"future":{"mode":"native"},"model":"wrong"}}
            """, Key("nagaai"));
        var wire = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("future_reply", wire);
        var multipart = host.Requests.First().RawBody!;
        Assert.Contains("image[]", multipart);
        Assert.Contains("mask", multipart);
        Assert.Contains("{\"mode\":\"native\"}", multipart);
        Assert.DoesNotContain("wrong", multipart);
        Assert.DoesNotContain("name=stream", multipart);

        using var speech = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"nagaai/tts-1","input":"hello","voice":"alloy","stream_format":"sse","nagaai":{"future":{{{Raw}}},"input":"wrong"}}
            """, Key("nagaai"));
        var output = await GatewayTests.Success(speech);
        Assert.Contains("AQID", output);
        Assert.Contains("speech.audio.done", output);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);
        Assert.Equal("hello", (string?)host.Requests.Last().Body!["input"]);
        Assert.Equal(Raw, host.Requests.Last().Body!["future"]!.ToJsonString());
    }

    [Theory]
    [InlineData("nagaai", "vendor/whisper-1", "/v1/audio/transcriptions", false)]
    [InlineData("sambanova", "vendor/whisper-1", "/v1/audio/transcriptions", true)]
    [InlineData("sambanova", "vendor/whisper-1/translate", "/v1/audio/translations", false)]
    public async Task Transcription_stream_preserves_metadata_and_routes_translation_to_its_own_endpoint(string provider,
        string model, string path, bool nativeStream)
    {
        await using var host = await Start(_ => nativeStream ? Sse(
            """{"type":"transcript.text.delta","delta":"hello"}""",
            """{"type":"transcript.text.done","text":"hello","future_reply":{"values":[null,false,0]}}""", "[DONE]")
            : Json("""{"text":"hello","language":"en","future_reply":{"values":[null,false,0]}}"""));
        using var response = await host.PostAsync("/api/transcriptions/stream", $$$$"""
            {"model":"{{{{provider}}}}/{{{{model}}}}","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true,
             "providerOptions":{"{{{{provider}}}}":{"future":{{{{Raw}}}},"model":"wrong","stream":true}}}
            """, Key(provider));
        var wire = await GatewayTests.Success(response);
        var finish = GatewayTests.Part(wire, "finish");
        Assert.Equal("hello", (string?)finish["text"]);
        Assert.Equal(Raw, finish["providerMetadata"]![provider]!["future_reply"]!.ToJsonString());
        Assert.Contains("\"type\":\"raw\"", wire);
        var request = Assert.Single(host.Requests);
        AssertAuth(request, provider);
        Assert.Equal(path, request.Path);
        Assert.Contains("vendor/whisper-1", request.RawBody);
        Assert.DoesNotContain("/translate", request.RawBody);
        Assert.DoesNotContain("wrong", request.RawBody);
        Assert.Equal(nativeStream, request.RawBody!.Contains("name=stream", StringComparison.Ordinal));
        Assert.Contains(Raw, request.RawBody);
    }

    [Fact]
    public async Task SambaNova_agent_continues_through_vercel_with_raw_interrupt_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/agent/deepresearch" => Json("""{"status":"interrupt","thread_id":"t-1","interrupt":{"message":"Continue?","choices":[true,false]},"file_ids":["f-1"]}"""),
            "/api/agent/deepresearch/interactive" => Json("""{"status":"success","result":"finished","thread_id":"t-1","artifacts":[{"id":"a-1","future":null}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync(Vercel, """
            {"model":"sambanova/agent/deepresearch","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Summarize the document"}]}]}
            """, Key("sambanova"));
        var wire = await GatewayTests.Success(first);
        Assert.Contains("Continue?", wire);
        Assert.Contains("t-1", wire);
        Assert.Contains("f-1", wire);

        using var next = await host.PostAsync(Vercel, $$$$"""
            {"model":"sambanova/agent/deepresearch","messages":[{"id":"u2","role":"user","parts":[{"type":"text","text":"yes"}]}],
             "providerMetadata":{"sambanova":{"threadId":"t-1","fileIdsJson":["f-1"],"resume":true,
             "future":{{{{Raw}}}},"authorization":"wrong","model":"wrong"}}}
            """, Key("sambanova"));
        var continued = await GatewayTests.Success(next);
        Assert.Contains("finished", continued);
        Assert.Contains("a-1", continued);
        var calls = host.Requests.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, request => { Assert.Equal("chat.sambanova.ai", request.Host); AssertAuth(request, "sambanova"); });
        Assert.Equal("Summarize the document", (string?)calls[0].Body!["prompt"]);
        var sent = calls[1].Body!;
        Assert.Equal("yes", (string?)sent["prompt"]);
        Assert.Equal("t-1", (string?)sent["thread_id"]);
        Assert.Equal("f-1", (string?)sent["file_ids_json"]![0]);
        Assert.True((bool?)sent["resume"]);
        Assert.Equal(Raw, sent["future"]!.ToJsonString());
        Assert.Null(sent["authorization"]);
        Assert.Null(sent["model"]);
    }

    [Fact]
    public async Task SambaNova_data_science_agent_uploads_inline_files_without_fetching_remote_urls()
    {
        await using var host = await Start(_ => Json("""{"status":"success","html":"<p>Analysis</p>"}"""));
        using var uploaded = await host.PostAsync(Responses, """
            {"model":"sambanova/agent/datascience","input":[{"role":"user","content":[{"type":"input_text","text":"Analyze"},
             {"type":"input_file","file_data":"data:text/csv;base64,YSxiCg==","filename":"report.csv"}]}],"sambanova":{"future":{"x":[1,2]}}}
            """, Key("sambanova"));
        Assert.Contains("Analysis", await GatewayTests.Success(uploaded));
        var request = Assert.Single(host.Requests);
        Assert.Equal("/api/agent/datascience", request.Path);
        Assert.Contains("report.csv", request.RawBody);
        Assert.Contains("text/csv", request.RawBody);
        Assert.Contains("a,b", request.RawBody);
        Assert.Contains("{\"x\":[1,2]}", request.RawBody);

        using var remote = await host.PostAsync(Responses, """
            {"model":"sambanova/agent/datascience","input":[{"role":"user","content":[{"type":"input_text","text":"Analyze"},
             {"type":"input_file","file_url":"https://example.org/report.csv"}]}]}
            """, Key("sambanova"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, remote.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task SambaNova_coding_accepts_inline_code_and_emits_a_responses_stream()
    {
        await using var host = await Start(_ => Json("""{"status":"success","result":"Analysis complete","native":{"flag":false}}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"sambanova/agent/coding","stream":true,"input":[{"role":"user","content":[{"type":"input_text","text":"Explain this code"},
             {"type":"input_file","filename":"sample.py","file_data":"data:text/plain;base64,eCA9IDE="}]}]}
            """, Key("sambanova"));
        var wire = await GatewayTests.Success(response);
        foreach (var frame in new[] { "response.output_item.added", "response.content_part.added", "response.output_text.delta",
            "response.output_text.done", "response.content_part.done", "response.output_item.done", "response.completed" })
            Assert.Contains(frame, wire);
        Assert.Contains("Analysis complete", wire);
        var request = Assert.Single(host.Requests);
        Assert.Equal("/api/agent/coding", request.Path);
        Assert.Equal("x = 1", (string?)request.Body!["code"]);
        Assert.Null(request.Body["stream"]);
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> reply) => StartAsync(reply, baiduNagaAISambaNova: true);
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static void AssertAuth(UpstreamRequest request, string provider)
    {
        Assert.Equal($"Bearer fixture-{provider}", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey(Key(provider).Item1));
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Audio()
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        return new(HttpStatusCode.OK) { Content = content };
    }
}
