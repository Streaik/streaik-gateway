using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Finora;
using Streaik.Providers.ILMU;
using Streaik.Providers.Inceptron;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class FinoraInceptronILMUTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Native = """{"values":[null,false,9007199254740993]}""";

    [Fact]
    public async Task Catalog_uses_the_correct_auth_and_keeps_limits_and_pricing()
    {
        await using var host = await Start(request => request.Host switch
        {
            "finorahq.org" => Catalog(request, "/api/v1/models", "finora", """{"data":[{"id":"vendor/Chat","owned_by":"finora"}]}"""),
            "api.inceptron.io" => Catalog(request, "/v1/models", null, """
                {"data":[{"id":"vendor/Chat","name":"Inceptron Chat","description":"catalog description","context_length":32768,
                "pricing":{"prompt":"0.000002","completion":0.000004,"input_cache_reads":"0.0000005","input_cache_writes":"0.000001"}}]}
                """),
            "api.ilmu.ai" => Catalog(request, "/v1/models", "ilmu", """
                {"data":[{"id":"ilmu-text","context_length":8192,"max_completion_tokens":1024,"created":123},
                         {"id":"ilmu-tts-v1"},{"id":"ilmu-stt-v1"},{"id":"ilmu-embed"},{"id":"ilmu-reranker"}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        }, keyless: true);

        using var anonymous = await host.GetAsync("/v1/models");
        var visible = (await Body(anonymous))["data"]!.AsArray();
        Assert.Single(visible);
        Assert.Equal("inceptron/vendor/Chat", (string?)visible[0]!["id"]);

        using var response = await host.GetAsync("/v1/models", Key("finora"), Key("inceptron"), Key("ilmu"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)models["finora/vendor/Chat"]!["type"]);
        var inceptron = models["inceptron/vendor/Chat"]!;
        Assert.Equal("Inceptron Chat", (string?)inceptron["name"]);
        Assert.Equal(32768, (int?)inceptron["context_window"]);
        Assert.Equal(0.000002m, (decimal?)inceptron["pricing"]!["input"]);
        Assert.Equal(0.000004m, (decimal?)inceptron["pricing"]!["output"]);
        Assert.Equal(0.0000005m, (decimal?)inceptron["pricing"]!["input_cache_read"]);
        Assert.Equal(0.000001m, (decimal?)inceptron["pricing"]!["input_cache_write"]);
        Assert.Equal(8192, (int?)models["ilmu/ilmu-text"]!["context_window"]);
        Assert.Equal(1024, (int?)models["ilmu/ilmu-text"]!["max_tokens"]);
        Assert.Equal(123, (int?)models["ilmu/ilmu-text"]!["created"]);
        Assert.Equal("speech", (string?)models["ilmu/ilmu-tts-v1"]!["type"]);
        Assert.Equal("transcription", (string?)models["ilmu/ilmu-stt-v1"]!["type"]);
        Assert.Equal("embedding", (string?)models["ilmu/ilmu-embed"]!["type"]);
        Assert.Equal("reranking", (string?)models["ilmu/ilmu-reranker"]!["type"]);

        static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest call, string path, string? provider, string result)
        {
            Assert.Equal(("GET", path), (call.Method, call.Path));
            Assert.Equal(provider is null ? null : Bearer(provider), call.Headers.GetValueOrDefault("Authorization"));
            return FixtureHost.Json(result);
        }
    }

    [Theory]
    [InlineData("finora", Chat, false)]
    [InlineData("finora", Responses, true)]
    [InlineData("finora", Messages, false)]
    [InlineData("finora", Vercel, true)]
    [InlineData("inceptron", Chat, true)]
    [InlineData("inceptron", Responses, false)]
    [InlineData("inceptron", Messages, true)]
    [InlineData("inceptron", Vercel, true)]
    [InlineData("ilmu", Chat, true)]
    [InlineData("ilmu", Responses, false)]
    [InlineData("ilmu", Responses, true)]
    [InlineData("ilmu", Messages, false)]
    [InlineData("ilmu", Vercel, true)]
    public async Task Text_uses_the_source_backend_and_passes_native_options(string provider, string route, bool stream)
    {
        var expected = provider == "ilmu" && route == Responses ? Responses : Chat;
        await using var host = await Start(call =>
        {
            Assert.Equal(Bearer(provider), call.Headers["Authorization"]);
            Assert.Equal(provider == "finora" ? "/api" + expected : expected, call.Path);
            Assert.Equal(stream, call.Stream);
            Assert.Equal("vendor/Chat", (string?)call.Body!["model"]);
            Assert.Equal(stream, (bool?)call.Body["stream"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["native_tuning"]));
            Assert.Null(call.Body[provider]);
            Assert.Null(call.Body["authorization"]);
            if (expected == Chat)
            {
                if (stream) return FixtureHost.Sse("""
                    {"id":"chatcmpl_1","object":"chat.completion.chunk","created":1,"model":"vendor/Chat","choices":[{"index":0,"delta":{"role":"assistant","content":"provider reply"},"finish_reason":"stop"}],"native_output":{"flag":true}}
                    """, "[DONE]");
                return FixtureHost.Json("""
                    {"id":"chatcmpl_1","object":"chat.completion","created":1,"model":"vendor/Chat","choices":[{"index":0,"message":{"role":"assistant","content":"provider reply"},"finish_reason":"stop"}],"native_output":{"flag":true}}
                    """);
            }
            const string result = """
                {"id":"resp_1","object":"response","created_at":1,"status":"completed","model":"vendor/Chat",
                 "output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"provider reply","annotations":[]}]}],
                 "native_output":{"flag":true}}
                """;
            if (!stream) return FixtureHost.Json(result);
            var compact = JsonNode.Parse(result)!.ToJsonString();
            return FixtureHost.Sse($$"""{"type":"response.created","sequence_number":0,"response":{{compact}} }""",
                """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"provider reply"}""",
                $$"""{"type":"response.completed","sequence_number":2,"response":{{compact}} }""");
        });

        var body = GatewayTests.Request(route, $"{provider}/vendor/Chat", stream);
        var options = JsonNode.Parse($$"""{"native_tuning":{{Native}},"model":"wrong","stream":{{(stream ? "false" : "true")}},"authorization":"not-a-key"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("provider reply", wire);
        Assert.Contains("native_output", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task ILMU_embeddings_and_reranking_keep_native_metadata_and_credential_boundaries()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Bearer("ilmu"), call.Headers["Authorization"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body!["future"]));
            Assert.Null(call.Body["api_key"]);
            return call.Path switch
            {
                "/v1/embeddings" when (string?)call.Body["model"] == "ilmu-embed" => FixtureHost.Json($$"""
                    {"object":"list","model":"ilmu-embed","data":[{"object":"embedding","index":0,"embedding":[0.25,0.75]}],
                     "usage":{"prompt_tokens":1,"total_tokens":1},"diagnostics":{{Native}}}
                    """),
                "/v1/rerank" when (string?)call.Body["model"] == "ilmu-rerank" && (int?)call.Body["top_n"] == 1 => FixtureHost.Json($$"""
                    {"id":"rank_1","results":[{"index":0,"score":0.2},{"index":1,"relevance_score":"0.9"}],
                     "diagnostics":{{Native}},"secret":{"api_key":"fixture-ilmu"} }
                    """),
                _ => throw new InvalidOperationException(call.Path)
            };
        });
        using var native = await host.PostAsync("/v1/embeddings", $$"""
            {"model":"ilmu/ilmu-embed","input":"a","ilmu":{"future":{{Native}},"api_key":"bad","model":"bad"} }
            """, Key("ilmu"));
        var vectors = await Body(native);
        Assert.Equal("ilmu/ilmu-embed", (string?)vectors["model"]);
        Assert.Equal(0.25m, (decimal?)vectors["data"]![0]!["embedding"]![0]);
        using var embedding = await host.PostAsync("/api/embeddings", $$"""
            {"model":"ilmu/ilmu-embed","values":["a"],"providerOptions":{"ilmu":{"future":{{Native}} } } }
            """, Key("ilmu"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), (await Body(embedding))["response"]!["body"]!["diagnostics"]));
        using var rerank = await host.PostAsync("/api/rerank", $$"""
            {"model":"ilmu/ilmu-rerank","query":"a","documents":{"type":"text","values":["a","b"]},"topN":1,
             "providerOptions":{"ilmu":{"future":{{Native}},"top_n":10,"model":"bad"} } }
            """, Key("ilmu"));
        var rank = await Body(rerank);
        Assert.Equal(1, (int?)Assert.Single(rank["ranking"]!.AsArray())!["index"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), rank["providerMetadata"]!["ilmu"]!["diagnostics"]));
        Assert.DoesNotContain("fixture-ilmu", rank.ToJsonString());
    }

    [Fact]
    public async Task ILMU_speech_passes_binary_audio_and_native_SSE()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/audio/speech", call.Path);
            Assert.Equal(Bearer("ilmu"), call.Headers["Authorization"]);
            Assert.Equal("ilmu-tts-v1", (string?)call.Body!["model"]);
            Assert.Equal("hello", (string?)call.Body["input"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["voice_settings"]));
            if (call.Stream)
            {
                Assert.Equal("sse", (string?)call.Body["stream_format"]);
                return FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","native_index":0}""",
                    """{"type":"speech.audio.done","usage":{"input_tokens":3},"native_trace":"speech"}""");
            }
            Assert.Equal("audio", (string?)call.Body["stream_format"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        using var synthesis = await host.PostAsync("/api/speech", $$"""
            {"model":"ilmu/ilmu-tts-v1","text":"hello","outputFormat":"wav","providerOptions":{
             "ilmu":{"voice_settings":{{Native}},"stream_format":"sse","model":"bad"} } }
            """, Key("ilmu"));
        Assert.Equal("AQID", (string?)(await Body(synthesis))["audio"]!["base64"]);
        using var stream = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"ilmu/ilmu-tts-v1","input":"hello","stream_format":"sse","voice":"voice","ilmu":{"voice_settings":{{Native}} } }
            """, Key("ilmu"));
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", events);
        Assert.Contains("native_trace", events);

        var chat = GatewayTests.Request(Vercel, "ilmu/ilmu-tts-v1", true);
        chat["providerMetadata"] = JsonNode.Parse($$"""{"ilmu":{"voice_settings":{{Native}} } }""");
        using var chatSpeech = await host.PostAsync(Vercel, chat.ToJsonString(), Key("ilmu"));
        var card = await GatewayTests.Success(chatSpeech);
        Assert.Contains("base64,AQID", card);
        Assert.Contains("\"type\":\"file\"", card);

        using var responsesSpeech = await host.PostAsync(Responses, $$"""
            {"model":"ilmu/ilmu-tts-v1","input":"hello","ilmu":{"voice_settings":{{Native}} } }
            """, Key("ilmu"));
        Assert.Contains("base64,AQID", await GatewayTests.Success(responsesSpeech));
    }

    [Fact]
    public async Task ILMU_transcription_uses_batch_multipart_and_keeps_native_details()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/audio/transcriptions", call.Path);
            Assert.Equal(Bearer("ilmu"), call.Headers["Authorization"]);
            Assert.Contains("ilmu-stt-v1", call.RawBody);
            Assert.Contains("9007199254740993", call.RawBody);
            Assert.DoesNotContain("name=stream", call.RawBody);
            Assert.DoesNotContain("wrong", call.RawBody);
            return FixtureHost.Json($$"""
                {"text":"complete transcript","language":"ms","duration":1.5,
                 "segments":[{"text":"complete transcript","startSecond":0.25,"end_second":1.5}],"diagnostics":{{Native}}}
                """);
        });
        using var result = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"ilmu/ilmu-stt-v1","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"ilmu":{"future":{{Native}},"model":"wrong","file":"wrong","stream":true} } }
            """, Key("ilmu"));
        var body = await Body(result);
        Assert.Equal("complete transcript", (string?)body["text"]);
        Assert.Equal(1.5, (double?)body["durationInSeconds"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), body["providerMetadata"]!["ilmu"]!["diagnostics"]));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("ilmu/ilmu-stt-v1"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$"""{"future":{{Native}},"file":"wrong"}"""), "ilmu");
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "audio.wav");
        using var stream = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("ilmu"));
        var events = await GatewayTests.Success(stream);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
        Assert.Contains("complete transcript", events);
    }

    [Fact]
    public async Task ILMU_transcription_accepts_plain_text_without_fabricating_segments()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/audio/transcriptions", call.Path);
            return new(HttpStatusCode.OK) { Content = new StringContent("completed as plain text") };
        });
        using var result = await host.PostAsync("/api/transcriptions", """
            {"model":"ilmu/ilmu-stt-v1","audio":"AQID","mediaType":"audio/wav"}
            """, Key("ilmu"));
        var body = await Body(result);
        Assert.Equal("completed as plain text", (string?)body["text"]);
        Assert.Empty(body["segments"]!.AsArray());
        Assert.Equal("completed as plain text", (string?)body["providerMetadata"]!["ilmu"]);
    }

    [Fact]
    public async Task ILMU_rejects_malformed_rerank_before_calling_and_redacts_upstream_errors()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"error":{"message":"Rate limited for fixture-ilmu"}}
            """, HttpStatusCode.TooManyRequests));
        using var bad = await host.PostAsync("/api/rerank", """
            {"model":"ilmu/ilmu-rerank","query":"a","documents":{"type":"text","values":[{"not":"text"}]}}
            """, Key("ilmu"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Empty(host.Requests);
        using var limited = await host.PostAsync("/api/rerank", """
            {"model":"ilmu/ilmu-rerank","query":"a","documents":{"type":"text","values":["hello"]}}
            """, Key("ilmu"));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.DoesNotContain("fixture-ilmu", await limited.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Inceptron_public_discovery_does_not_allow_keyless_chat()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream call."));
        using var catalog = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(catalog))["data"]!.AsArray());
        using var chat = await host.PostAsync(Chat, GatewayTests.Request(Chat, "inceptron/vendor/Chat", false).ToJsonString());
        Assert.Equal(HttpStatusCode.Unauthorized, chat.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool keyless = false)
        => FixtureHost.StartAsync(reply, configure: services => services.AddFinora().AddInceptron().AddILMU(),
            configureHost: builder => builder.Configuration["Providers:inceptron:AllowKeylessModelListing"] = keyless.ToString(),
            additionalHttpClients: ["finora", "inceptron", "ilmu"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static string Bearer(string provider) => "Bearer " + Key(provider).Item2;
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
