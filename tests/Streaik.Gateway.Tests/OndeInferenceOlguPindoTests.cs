using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class OndeInferenceOlguPindoTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private static readonly (string, string) Onde = ("X-ondeinference-Key", "app-id:app-secret");
    private static readonly (string, string) Olgu = ("X-olgu-Key", "olgu_sk_fixture");
    private static readonly (string, string) Pindo = ("X-pindo-Key", "pindo-fixture");
    private const string Asset = "https://pindo-ai-api-generated.s3.af-south-1.amazonaws.com/93ebe795-9a9e-4c8f-a940-090ce78be382.wav";
    private const string Speech = """{"model":"pindo/tts/rw","text":"Muraho"}""";
    private const string Transcript = """{"code":200,"status":"success","object":"stt","error":null,"data":{"text":"Muraho","uploaded_audio_url":"path/clip.wav"}}""";

    [Fact]
    public async Task Discovery_is_credential_scoped_and_only_audio_is_static()
    {
        await using var host = await Start(r => (r.Host, r.Path, r.Headers["Authorization"]) switch
        {
            ("cloud.ondeinference.com", "/v1/models", "Bearer app-id:app-secret") => FixtureHost.Json("""{"data":[{"id":"onde-air"},{"id":"app/private"}]}"""),
            ("olgu.ai", "/api/v1/models", "Bearer olgu_sk_fixture") => FixtureHost.Json("""{"data":[{"id":"olgu-8b"},{"id":"future"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var missing = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var listed = await host.GetAsync("/v1/models", Onde, Olgu, Pindo);
        var models = JsonNode.Parse(await Success(listed))!["data"]!.AsArray();
        Assert.Equal(2, host.Requests.Count);
        JsonNode Model(string id) => Assert.Single(models, row => row!["id"]!.ToString() == id)!;
        foreach (var id in new[] { "ondeinference/onde-air", "ondeinference/app/private", "olgu/olgu-8b", "olgu/future" })
        {
            Assert.Equal("language", (string?)Model(id)["type"]);
            Assert.Null(Model(id)["pricing"]);
        }
        Assert.DoesNotContain(models, row => (string?)row!["id"] == "ondeinference/onde-balanced");
        foreach (var code in new[] { "rw", "sw", "lg" }) Assert.Equal("transcription", (string?)Model("pindo/stt/" + code)["type"]);
        Assert.Equal("speech", (string?)Model("pindo/tts/rw")["type"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    [InlineData(Web, true)]
    public async Task Onde_uses_chat_for_native_and_bridged_turns(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, Request(route, "ondeinference/app/private", stream).ToJsonString(), Onde);
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("cloud.ondeinference.com", sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("Bearer app-id:app-secret", sent.Headers["Authorization"]);
        Assert.Equal("app/private", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Web, true)]
    public async Task Olgu_preserves_sources_usage_and_lira_without_billing_the_balance(string route, bool stream)
    {
        const string usage = """{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10,"native_counter":17}""";
        const string detail = """{"cost_try":0.101,"balance_try":99.899,"sources":[{"title":"Reference","url":"https://example.org","date":"2026-01-02"}]}""";
        var rows = new Meter();
        await using var host = await Start(r => r.Stream ? FixtureHost.Sse(
            """{"id":"o1","model":"olgu-8b","created":1,"choices":[{"index":0,"delta":{"content":"Merhaba"},"finish_reason":"stop"}]}""",
            $$"""{"id":"o1","model":"olgu-8b","created":1,"choices":[],"usage":{{usage}},"olgu":{{detail}} }""", "[DONE]")
            : FixtureHost.Json($$"""{"id":"o1","model":"olgu-8b","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"Merhaba"},"finish_reason":"stop"}],"usage":{{usage}},"olgu":{{detail}} }"""), rows);
        var body = Request(route, "olgu/olgu-8b", stream);
        if (route == Chat) body["olgu"] = new JsonObject { ["web_search"] = true };
        else body[route == Web ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"olgu":{"web_search":true}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Olgu);
        var wire = await Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("olgu.ai", sent.Host);
        Assert.Equal("/api/v1/chat/completions", sent.Path);
        Assert.Equal("Bearer olgu_sk_fixture", sent.Headers["Authorization"]);
        Assert.True((bool?)sent.Body!["olgu"]?["web_search"]);
        Assert.Null(sent.Body["web_search"]);
        Assert.Null(sent.Body["tools"]);
        if (stream) Assert.True((bool?)sent.Body["stream_options"]?["include_usage"]);
        Assert.Contains("Merhaba", wire);
        Assert.Contains("Reference", wire);
        Assert.Contains("2026-01-02", wire);
        Assert.Contains("\"balance_try\":99.899", wire);
        Assert.Contains("\"native_counter\":17", wire);
        Assert.DoesNotContain("\"cost\":", wire);
        var record = await rows.Next();
        Assert.Equal(8, record.InputTokens);
        Assert.Equal(0.101m, record.Usage.GetProperty("cost_try").GetDecimal());
        Assert.False(record.Usage.TryGetProperty("balance_try", out _));
        Assert.Null(record.Cost);
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("-1", false)]
    [InlineData("null", false)]
    [InlineData("\"bad\"", false)]
    public async Task Olgu_only_meters_valid_request_charges(string charge, bool valid)
    {
        var rows = new Meter();
        await using var host = await Start(_ => FixtureHost.Json($$$"""{"id":"o1","model":"olgu-8b","choices":[{"message":{"role":"assistant","content":"OK"}}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2},"olgu":{"balance_try":45,"cost_try":{{{charge}}}}}"""), rows);
        using var response = await host.PostAsync(Chat, Request(Chat, "olgu/olgu-8b", false).ToJsonString(), Olgu);
        await Success(response);
        var record = await rows.Next();
        Assert.Equal(valid, record.Usage.TryGetProperty("cost_try", out var amount));
        if (valid) Assert.Equal(0m, amount.GetDecimal());
        Assert.Null(record.Cost);
    }

    [Fact]
    public async Task Olgu_function_call_and_tool_result_replay_keep_ids_and_arguments()
    {
        await using var host = await Start(r => r.Body!["messages"]!.AsArray().Count > 1 ? FixtureHost.Reply(r with { Path = Chat })
            : FixtureHost.Json("""{"id":"o1","model":"olgu-8b","choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"call-1","type":"function","function":{"name":"lookup","arguments":"{\"id\":42}"}}]}}]}"""));
        var body = Request(Chat, "olgu/olgu-8b", false);
        body["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]""");
        body["tool_choice"] = "required";
        using var first = await host.PostAsync(Chat, body.ToJsonString(), Olgu);
        var turn = JsonNode.Parse(await Success(first))!["choices"]![0]!["message"]!;
        body["messages"]!.AsArray().Add(turn.DeepClone());
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"tool","tool_call_id":"call-1","content":"found"}"""));
        body["tool_choice"] = "auto";
        using var next = await host.PostAsync(Chat, body.ToJsonString(), Olgu);
        await Success(next);
        Assert.Equal("required", (string?)host.Requests.First().Body!["tool_choice"]);
        var sent = host.Requests.Last().Body!;
        Assert.Equal("lookup", (string?)sent["tools"]![0]!["function"]!["name"]);
        Assert.Equal("{\"id\":42}", (string?)sent["messages"]![1]!["tool_calls"]![0]!["function"]!["arguments"]);
        Assert.Equal("call-1", (string?)sent["messages"]![2]!["tool_call_id"]);
        Assert.Null(sent["olgu"]);
    }

    [Theory]
    [InlineData("""{"type":"json_object"}""")]
    [InlineData("""{"type":"json_schema","json_schema":{"name":"report","schema":{"type":"object","additionalProperties":false}}}""")]
    public async Task Structured_output_goes_through_unchanged_unless_search_is_enabled(string format)
    {
        await using var host = await Start(r => FixtureHost.Reply(r with { Path = Chat }));
        var body = Request(Chat, "olgu/olgu-8b", false);
        body["response_format"] = JsonNode.Parse(format);
        using var response = await host.PostAsync(Chat, body.ToJsonString(), Olgu);
        await Success(response);
        Assert.True(JsonNode.DeepEquals(body["response_format"], Assert.Single(host.Requests).Body!["response_format"]));
        body["olgu"] = new JsonObject { ["web_search"] = true };
        using var conflict = await host.PostAsync(Chat, body.ToJsonString(), Olgu);
        Assert.InRange((int)conflict.StatusCode, 400, 499);
        body.Remove("response_format");
        body["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"lookup"}}]""");
        using var tools = await host.PostAsync(Chat, body.ToJsonString(), Olgu);
        Assert.InRange((int)tools.StatusCode, 400, 499);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Olgu_responses_schema_is_translated_before_checking_for_search_conflicts()
    {
        await using var host = await Start(r => FixtureHost.Reply(r with { Path = Chat }));
        var body = Request(Responses, "olgu/olgu-8b", false);
        body["text"] = JsonNode.Parse("""{"format":{"type":"json_schema","name":"report","schema":{"type":"object","additionalProperties":false}}}""");
        using var valid = await host.PostAsync(Responses, body.ToJsonString(), Olgu);
        await Success(valid);
        var format = Assert.Single(host.Requests).Body!["response_format"]!;
        Assert.Equal("json_schema", (string?)format["type"]);
        Assert.Equal("report", (string?)format["json_schema"]!["name"]);
        Assert.False((bool?)format["json_schema"]!["schema"]!["additionalProperties"]);
        body["providerOptions"] = JsonNode.Parse("""{"olgu":{"web_search":true}}""");
        using var invalid = await host.PostAsync(Responses, body.ToJsonString(), Olgu);
        Assert.InRange((int)invalid.StatusCode, 400, 499);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("rw")]
    [InlineData("sw")]
    [InlineData("lg")]
    public async Task Pindo_sends_only_multipart_audio_to_the_selected_language(string lang)
    {
        await using var host = await Start(_ => FixtureHost.Json(Transcript));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("pindo/stt/" + lang), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Pindo);
        var wire = await Success(response);
        Assert.Contains("Muraho", wire);
        Assert.Contains("path/clip.wav", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.pindo.io", sent.Host);
        Assert.Equal("/ai/stt/" + lang, sent.Path);
        Assert.Equal("Bearer pindo-fixture", sent.Headers["Authorization"]);
        Assert.Contains("multipart/form-data", sent.ContentType);
        Assert.Contains("name=audio", sent.RawBody!.Replace("\"", ""));
        Assert.DoesNotContain("name=model", sent.RawBody.Replace("\"", ""));
    }

    [Theory]
    [InlineData("/api/transcriptions", """{"model":"pindo/stt/sw","audio":"AQID","mediaType":"audio/wav"}""")]
    [InlineData(Web, """{"model":"pindo/stt/sw","messages":[{"role":"user","id":"u","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}""")]
    [InlineData(Chat, """{"model":"pindo/stt/sw","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}""")]
    public async Task Pindo_transcription_never_downloads_the_upload(string route, string body)
    {
        await using var host = await Start(_ => FixtureHost.Json(Transcript));
        using var response = await host.PostAsync(route, body, Pindo);
        var wire = await Success(response);
        Assert.Contains("Muraho", wire);
        if (route == Web) Assert.Contains("transcribe_audio", wire);
        Assert.Equal("/ai/stt/sw", Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData("/api/speech")]
    [InlineData("/v1/audio/speech")]
    [InlineData(Web)]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    public async Task Pindo_speech_download_is_separate_bounded_and_credential_free(string route)
    {
        await using var host = await Start(r => r.Method == "POST" ? Generated(Asset) : Audio());
        var body = route switch
        {
            "/api/speech" => """{"model":"pindo/tts/rw","text":"hello","providerOptions":{"pindo":{"speech_rate":1.25}}}""",
            "/v1/audio/speech" => """{"model":"pindo/tts/rw","input":"hello","speed":1.25,"response_format":"wav"}""",
            _ => Request(route, "pindo/tts/rw", false).ToJsonString()
        };
        using var response = await host.PostAsync(route, body, Pindo);
        if (route == "/v1/audio/speech")
        {
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        }
        else
        {
            var wire = await Success(response);
            Assert.Contains("AQID", wire);
            if (route == Web) Assert.Contains("synthesize_speech", wire);
            Assert.DoesNotContain("\"cost\":", wire);
        }
        Assert.Collection(host.Requests, post =>
        {
            Assert.Equal("api.pindo.io", post.Host);
            Assert.Equal("/ai/tts/rw", post.Path);
            Assert.Equal("Bearer pindo-fixture", post.Headers["Authorization"]);
            Assert.Equal(3, post.Body!.AsObject().Count);
            Assert.Equal("hello", (string?)post.Body["text"]);
            Assert.Equal("rw", (string?)post.Body["lang"]);
            Assert.Equal(route.EndsWith("/speech") ? 1.25 : 1.0, (double?)post.Body["speech_rate"]);
        }, get =>
        {
            Assert.Equal("GET", get.Method);
            Assert.Equal(Asset, "https://" + get.Host + get.Path);
            Assert.False(get.Headers.ContainsKey("Authorization"));
            Assert.DoesNotContain(get.Headers.Keys, name => name.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Theory]
    [InlineData("path/clip.wav")]
    [InlineData("http://example.org/a.wav")]
    [InlineData("https://127.0.0.1/a.wav")]
    [InlineData("https://a:b@example.org/a.wav")]
    [InlineData("https://example.org:8080/a.wav")]
    [InlineData("https://example.org/a.wav?token=pindo-fixture")]
    [InlineData(null)]
    public async Task Untrusted_urls_and_error_envelopes_do_not_trigger_a_download(string? url)
    {
        await using var host = await Start(_ => url is not null ? Generated(url) : FixtureHost.Json(
            $$$"""{"code":400,"object":"tts","status":"error","error":"failed","data":{"generated_audio_url":"{{{Asset}}}"}}"""));
        using var response = await host.PostAsync("/api/speech", Speech, Pindo);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("oversize")]
    [InlineData("html")]
    [InlineData("empty")]
    public async Task Invalid_media_never_returns_audio_or_retries(string mode)
    {
        await using var host = await Start(r =>
        {
            if (r.Method == "POST") return Generated(Asset);
            var reply = Audio();
            if (mode == "redirect") { reply.StatusCode = HttpStatusCode.Redirect; reply.Headers.Location = new("https://example.org/"); }
            if (mode == "oversize") reply.Content.Headers.ContentLength = 100_000_000;
            if (mode == "html") reply.Content.Headers.ContentType = new("text/html");
            if (mode == "empty") reply.Content = new ByteArrayContent([]);
            return reply;
        });
        using var response = await host.PostAsync("/api/speech", Speech, Pindo);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/speech", Speech, "/ai/tts/rw")]
    [InlineData("/api/transcriptions", """{"model":"pindo/stt/lg","audio":"AQID","mediaType":"audio/wav"}""", "/ai/stt/lg")]
    public async Task Pindo_authentication_failure_never_falls_back_to_public(string route, string body, string expected)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":"unauthorized"}""", HttpStatusCode.Unauthorized));
        using var response = await host.PostAsync(route, body, Pindo);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(expected, Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Pindo_requires_credentials_and_rejects_conflicting_inputs_before_inference()
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var missing = await host.PostAsync("/api/speech", Speech);
        Assert.InRange((int)missing.StatusCode, 400, 499);
        Assert.Contains("pindo", await missing.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        using var conflict = await host.PostAsync("/api/transcriptions", """{"model":"pindo/stt/rw","audio":"AQID","mediaType":"audio/wav","providerOptions":{"pindo":{"lang":"sw"}}}""", Pindo);
        Assert.InRange((int)conflict.StatusCode, 400, 499);
        using var missingStt = await host.PostAsync("/api/transcriptions", """{"model":"pindo/stt/rw","audio":"AQID","mediaType":"audio/wav"}""");
        Assert.InRange((int)missingStt.StatusCode, 400, 499);
        using var language = await host.PostAsync("/api/speech", """{"model":"pindo/tts/rw","text":"Hi","language":"sw"}""", Pindo);
        Assert.InRange((int)language.StatusCode, 400, 499);
        using var invalid = await host.PostAsync("/api/speech", """{"model":"pindo/tts/rw","text":"Hi","speed":3}""", Pindo);
        Assert.InRange((int)invalid.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    private static HttpResponseMessage Generated(string url) => FixtureHost.Json(
        $$$"""{"code":200,"object":"tts","status":"success","error":null,"data":{"generated_audio_url":"{{{url}}}"}}""");

    private static HttpResponseMessage Audio() => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, Meter? meter = null)
        => FixtureHost.StartAsync(reply, services =>
        {
            services.AddOndeInference().AddOlgu().AddPindo();
            if (meter is null) return;
            services.AddSingleton<IUsageWriter>(meter);
            services.AddSingleton<IUsageUserIdResolver>(meter);
            services.AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["ondeinference", "olgu", "pindo", "pindo-assets"]);

    private sealed class Meter : IUsageWriter, IUsageUserIdResolver
    {
        private readonly TaskCompletionSource<UsageRecord> row = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Resolve(ClaimsPrincipal? principal) => "fixture-subject";
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            row.SetResult(record);
            return Task.CompletedTask;
        }
        public Task<UsageRecord> Next() => row.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
