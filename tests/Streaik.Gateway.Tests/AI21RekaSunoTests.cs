using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.AI21;
using Streaik.Providers.RekaAI;
using Streaik.Providers.SunoAPI;

namespace Streaik.Gateway.Tests;

public sealed class AI21RekaSunoTests
{
    private static readonly (string, string) AI21 = ("X-AI21-Key", "fixture-ai21");
    private static readonly (string, string) Reka = ("X-RekaAI-Key", "fixture-reka");
    private static readonly (string, string) Suno = ("X-SunoAPI-Key", "fixture-suno");
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";

    [Fact]
    public async Task Model_catalogs_are_credential_scoped_and_preserve_native_ids_prices_and_types()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.reka.ai", "/v1/models"), (request.Host, request.Path));
            Assert.Equal(Reka.Item2, request.Headers["X-Api-Key"]);
            return FixtureHost.Json("""
                {"data":[{"id":"rekaai/vendor/MixedCase","name":"Reka Video","context_length":64000,"max_output_length":4096,"pricing":{"prompt":"0.000001","completion":0.000002}}]}
                """);
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("jamba-mini", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Suno, Reka, AI21);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(.0000002m, (decimal?)models["ai21/jamba-mini"]!["pricing"]!["input"]);
        Assert.Equal("language", (string?)models["ai21/maestro"]!["type"]);
        Assert.Equal("speech", (string?)models["sunoapi/V4_5ALL"]!["type"]);
        Assert.Equal("transcription", (string?)models["rekaai/reka-flash-3-stt"]!["type"]);
        Assert.Equal(4096, (int?)models["rekaai/vendor/MixedCase"]!["max_tokens"]);
        Assert.Equal(.000002m, (decimal?)models["rekaai/vendor/MixedCase"]!["pricing"]!["output"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, true)]
    public async Task Jamba_reuses_chat_adapters_and_flattens_text(string route, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        using var response = await host.PostAsync(route, Turn(route, "ai21/jamba-mini", "ai21", stream), AI21, Reka);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire, StringComparison.OrdinalIgnoreCase);
        var request = Assert.Single(host.Requests);
        Assert.Equal(("api.ai21.com", "/studio/v1/chat/completions"), (request.Host, request.Path));
        Assert.Equal($"Bearer {AI21.Item2}", request.Headers["Authorization"]);
        Assert.Equal("jamba-mini", (string?)request.Body!["model"]);
        Assert.Equal("hello", (string?)request.Body["messages"]![0]!["content"]);
        Assert.True((bool?)request.Body["native"]!["values"]![0]);
        Assert.Null(request.Body["authorization"]);
        Assert.Equal(stream, (bool?)request.Body["stream"] ?? false);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Maestro_preserves_raw_result_requirements_and_sources_on_existing_routes(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.ai21.com", request.Host);
            Assert.Equal($"Bearer {AI21.Item2}", request.Headers["Authorization"]);
            if (request.Path == "/studio/v1/maestro/runs" && route == Responses)
                return FixtureHost.Json("""{"id":"run 1","status":"in_progress"}""");
            Assert.Equal(route == Responses ? "/studio/v1/maestro/runs/run%201" : "/studio/v1/maestro/runs", request.Path);
            return FixtureHost.Json("""
                {"id":"run 1","status":"completed","result":"The Maestro answer.","requirements_result":{"score":0.95,"custom":true},
                 "data_sources":{"web_search":[{"url":"https://example.com/source","score":0.8}],"file_search":[{"file_id":"file-9","file_name":"facts.pdf","score":0.7}],
                 "tool_calls":[{"tool_name":"lookup","server_label":"docs","parameters":{"term":"fixture"},"response":{"found":true}}]},
                 "native_trace":{"nested":[1,null]},"authorization":"fixture-ai21"}
                """);
        });
        var body = JsonNode.Parse(Turn(route, "ai21/maestro", "ai21", stream))!;
        if (route == Chat) body["response_format"] = JsonNode.Parse("""
            {"type":"json_schema","json_schema":{"name":"answer_schema","schema":{"type":"object"},"strict":true}}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), AI21);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("The Maestro answer.", wire);
        Assert.Contains("native_trace", wire);
        Assert.Contains("requirements_result", wire);
        Assert.Contains("https://example.com/source", wire);
        Assert.DoesNotContain(AI21.Item2, wire);
        var submit = Assert.Single(host.Requests, request => request.Body is not null);
        Assert.Equal("hello", (string?)submit.Body!["input"]);
        Assert.False((bool?)submit.Body["native"]!["values"]![1]);
        Assert.Contains(submit.Body["include"]!.AsArray(), value => (string?)value == "requirements_result");
        if (route == Chat) Assert.Contains(submit.Body["requirements"]!.AsArray(), requirement => (string?)requirement?["name"] == "answer_schema");
        Assert.Null(submit.Body["authorization"]);
    }

    [Fact]
    public async Task Maestro_returns_protocol_failure_without_echoing_credentials()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"id":"failed-1","status":"failed","error":{"message":"Rejected fixture-ai21"},"trace":{"code":17}}
            """));
        using var response = await host.PostAsync(Responses, """{"model":"ai21/maestro","input":"hello","stream":true}""", AI21);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.failed", wire);
        Assert.Contains("trace", wire);
        Assert.DoesNotContain(AI21.Item2, wire);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Vercel)]
    public async Task Reka_video_uses_native_video_url_and_preserves_unknown_fields(string route)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        var body = route == Chat
            ? """{"model":"rekaai/reka-flash-research","messages":[{"role":"user","content":[{"type":"text","text":"hello"},{"type":"file","file":{"filename":"clip.mp4","file_data":"data:video/mp4;base64,AQID"}}]}],"rekaai":{"thinking_tier":"high","unknown":{"items":[1,null]}}}"""
            : """{"model":"rekaai/reka-flash-research","messages":[{"id":"msg","role":"user","parts":[{"type":"text","text":"hello"},{"type":"file","mediaType":"video/mp4","filename":"clip.mp4","url":"data:video/mp4;base64,AQID"}]}],"providerMetadata":{"rekaai":{"thinking_tier":"high","unknown":{"items":[1,null]}}}}""";
        using var response = await host.PostAsync(route, body, Reka, AI21);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire, StringComparison.OrdinalIgnoreCase);
        var request = Assert.Single(host.Requests);
        Assert.Equal(("api.reka.ai", Chat), (request.Host, request.Path));
        Assert.Equal(Reka.Item2, request.Headers["X-Api-Key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var part = request.Body!["messages"]![0]!["content"]![1]!;
        Assert.Equal("video_url", (string?)part["type"]);
        Assert.Equal("data:video/mp4;base64,AQID", (string?)part["video_url"]);
        Assert.Null(request.Body["unknown"]!["items"]![1]);
    }

    [Fact]
    public async Task Reka_buffered_transcription_preserves_native_reply_in_existing_metadata_slot()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"choices":[{"message":{"content":[{"type":"text","text":"first "},{"type":"text","text":"second"}]}}],
             "usage":{"prompt_tokens":7,"custom_usage":true},"trace":{"items":[1,null]},"api_key":"fixture-reka"}
            """));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"rekaai/reka-flash-3-stt","mediaType":"audio/wav","audio":"AQID",
             "providerOptions":{"rekaai":{"prompt":"Proper nouns","temperature":0,"language":"en","stream":true,"extras":[false,null]}}}
            """, Reka);
        var result = await Body(response);
        Assert.Equal("first second", (string?)result["text"]);
        Assert.True((bool?)result["providerMetadata"]!["rekaai"]!["usage"]!["custom_usage"]);
        Assert.Equal(1, (int?)result["response"]!["body"]!["trace"]!["items"]![0]);
        Assert.Null(result["response"]!["body"]!["api_key"]);
        var request = Assert.Single(host.Requests);
        Assert.Equal("data:audio/wav;base64,AQID", (string?)request.Body!["messages"]![0]!["content"]![0]!["audio_url"]);
        Assert.Contains("Proper nouns", (string?)request.Body["messages"]![0]!["content"]![1]!["text"]);
        Assert.Null(request.Body["language"]);
        Assert.False((bool?)request.Body["stream"]);
        Assert.False((bool?)request.Body["extras"]![0]);
    }

    [Fact]
    public async Task Reka_multipart_streams_transcript_deltas_and_done_without_chat_chunks()
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StringContent(
            "data: {\"choices\":[{\"delta\":{\"content\":\"first \"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"second\"}}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") });
        using var form = new MultipartFormDataContent();
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "sample.wav");
        form.Add(new StringContent("rekaai/reka-flash-3-stt"), "model");
        form.Add(new StringContent("true"), "stream");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Reka);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("first second", wire);
        Assert.DoesNotContain("choices", wire);
        Assert.True((bool?)Assert.Single(host.Requests).Body!["stream"]);
    }

    [Fact]
    public async Task Suno_uses_host_callback_and_separate_asset_transport_with_raw_job_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/generate" => FixtureHost.Json("""{"code":200,"data":{"taskId":"t/1"}}"""),
            "/api/v1/generate/record-info?taskId=t%2F1" => FixtureHost.Json("""
                {"code":200,"data":{"taskId":"t/1","status":"SUCCESS","trace":{"values":[1,null]},"response":{"sunoData":[
                 {"audioUrl":"https://cdn.example.com/song.mp3?token=hidden","title":"Song"},{"audioUrl":"https://cdn.example.com/second.mp3?token=hidden"}]}}}
                """),
            "/song.mp3?token=hidden" => Audio(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"sunoapi/V5","text":"A short song","outputFormat":"wav","providerOptions":{"sunoapi":{"callBackUrl":"https://wrong.example/","model":"wrong","native":[1,null]}}}
            """, Suno, Reka);
        var result = await Body(response);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("mp3", (string?)result["audio"]!["format"]);
        Assert.Equal(1, (int?)result["providerMetadata"]!["sunoapi"]!["raw"]!["data"]!["trace"]!["values"]![0]);
        Assert.DoesNotContain("token=hidden", result.ToJsonString());
        var submit = Assert.Single(host.Requests, request => request.Path == "/api/v1/generate");
        Assert.Equal("https://fixture.example/callback", (string?)submit.Body!["callBackUrl"]);
        Assert.Equal("V5", (string?)submit.Body["model"]);
        Assert.Equal(1, (int?)submit.Body["native"]![0]);
        foreach (var api in host.Requests.Where(request => request.Host == "api.sunoapi.org"))
            Assert.Equal($"Bearer {Suno.Item2}", api.Headers["Authorization"]);
        var asset = Assert.Single(host.Requests, request => request.Host == "cdn.example.com");
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.False(asset.Headers.ContainsKey(Suno.Item1));
    }

    [Fact]
    public async Task Suno_terminal_failure_does_not_fetch_any_asset()
    {
        await using var host = await Start(request => request.Path.EndsWith("/generate", StringComparison.Ordinal)
            ? FixtureHost.Json("""{"data":{"taskId":"failed"}}""")
            : FixtureHost.Json("""{"data":{"status":"GENERATE_AUDIO_FAILED","response":{"sunoData":[{"audioUrl":"https://cdn.example.com/no.mp3"}]}}}"""));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"sunoapi/V5","input":"A short song"}""", Suno);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("api.sunoapi.org", request.Host));
    }

    [Fact]
    public async Task Suno_pending_poll_respects_client_cancellation()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Path == "/api/v1/generate") return FixtureHost.Json("""{"data":{"taskId":"pending"}}""");
            Assert.Equal("/api/v1/generate/record-info?taskId=pending", request.Path);
            polled.TrySetResult();
            return FixtureHost.Json("""{"data":{"status":"PENDING"}}""");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/speech")
        {
            Content = new StringContent("""{"model":"sunoapi/V5","input":"A short song"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Suno.Item1, Suno.Item2);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = host.Client.SendAsync(request, cancellation.Token);
        await polled.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await result);
        Assert.Equal(2, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAI21().AddRekaAI().AddSunoAPI(),
            configureHost: host => host.Configuration["Providers:sunoapi:CallbackUrl"] = "https://fixture.example/callback",
            additionalHttpClients: ["ai21", "rekaai", "sunoapi", "sunoapi-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Audio()
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new("audio/mpeg");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static string Turn(string route, string model, string id, bool stream)
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"messages":[{"role":"user","content":[{"type":"text","text":"hello"}]}],"max_tokens":32}""",
            Vercel => """{"messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":[{"type":"text","text":"hello"}]}]}"""
        })!;
        body["model"] = model;
        if (route != Vercel) body["stream"] = stream;
        var options = JsonNode.Parse("""{"native":{"values":[true,false,null]},"authorization":"forged","input":"forged","model":"forged","requirements":[{"name":"correctness"}]}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [id] = options };
        else body[id] = options;
        return body.ToJsonString();
    }
}
