using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Aditya;
using Streaik.Providers.Anymize;
using Streaik.Providers.Kataleptic;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class AnymizeKatalepticAdityaTests
{
    private const string Job = "11111111-1111-4111-8111-111111111111";
    private const string Answer = """{"id":"chat_1","object":"chat.completion","created":1,"model":"native","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop","native_finish_reason":"provider_stop"}],"provider":"fixture","usage":{"prompt_tokens":8,"completion_tokens":3,"reasoning_tokens":5,"total_tokens":16,"cost":0.01}}""";
    private const string Delta = """{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"native","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""";
    private static readonly (string, string) Any = ("X-anymize-Key", "anymize-fixture");
    private static readonly (string, string) Kat = ("X-kataleptic-Key", "kataleptic-fixture");
    private static readonly (string, string) Aditya = ("X-adityalab-Key", "adityalab-fixture");

    [Fact]
    public async Task Anymize_routes_native_text_protocols_and_never_falls_back_from_anonymous()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("app.anymize.ai", r.Host);
            AssertBearer(r, Any);
            return r.Path switch
            {
                "/api/v1/llm/chat/completions" => FixtureHost.Json(Answer),
                "/api/v1/llm-anonymous/chat/completions" when r.Stream => FixtureHost.Sse(Delta, "[DONE]"),
                "/api/v1/llm-anonymous/chat/completions" => FixtureHost.Json("""{"error":{"message":"Unavailable"}}""", HttpStatusCode.ServiceUnavailable),
                "/api/v1/llm/responses" => FixtureHost.Reply(r with { Path = "/v1/responses" }),
                "/api/v1/messages" => FixtureHost.Reply(r with { Path = "/v1/messages" }),
                "/api/v1/llm/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1}}"""),
                _ => Unexpected(r)
            };
        });
        using var chat = await host.PostAsync("/v1/chat/completions", Chat("anymize/fountain-2.0"), Any);
        await GatewayTests.Success(chat);
        using var anonymous = await host.PostAsync("/v1/chat/completions", Chat("anymize/fountain-2.0", ""","stream":true,"providerOptions":{"anymize":{"anonymous":true,"language":"en"}}"""), Any);
        Assert.Contains("hello", await GatewayTests.Success(anonymous));
        Assert.Null(host.Requests.Last().Body!["anonymous"]);
        Assert.Equal("en", (string?)host.Requests.Last().Body!["language"]);
        using var unavailable = await host.PostAsync("/v1/chat/completions", Chat("anymize/fountain-2.0", ""","anonymous":true"""), Any);
        Assert.False(unavailable.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Path == "/api/v1/llm/chat/completions");
        using var responses = await host.PostAsync("/v1/responses", """{"model":"anymize/fountain-2.0","input":"hello","stream":true}""", Any);
        Assert.Contains("response.completed", await GatewayTests.Success(responses));
        using var messages = await host.PostAsync("/v1/messages", Chat("anymize/anthropic/claude-haiku-4.5", ""","max_tokens":32"""), Any);
        Assert.Contains("end_turn", await GatewayTests.Success(messages));
        Assert.Equal("2023-06-01", host.Requests.Last().Headers["anthropic-version"]);
        using var streamedMessages = await host.PostAsync("/v1/messages", Chat("anymize/anthropic/claude-haiku-4.5", ""","max_tokens":32,"stream":true"""), Any);
        Assert.Contains("message_stop", await GatewayTests.Success(streamedMessages));
        using var embeddings = await host.PostAsync("/v1/embeddings", """{"model":"anymize/embedding","input":"hello","input_type":"query","output_dimension":256}""", Any);
        Assert.Equal(0.5, (double?)((await Body(embeddings))["data"]![0]!["embedding"]![0]));
        Assert.Equal(256, (int?)host.Requests.Last().Body!["output_dimension"]);
        Assert.Null(host.Requests.Last().Body!["model"]);
    }

    [Fact]
    public async Task Anymize_agents_keep_exact_asset_scope_and_deliver_late_citations()
    {
        const string citation = """{"chunk_id":"chunk-1","citation_url":"https://app.anymize.ai/citation/1","title":"Evidence"}""";
        await using var host = await Start(r =>
        {
            AssertBearer(r, Any);
            return r.Path switch
            {
                "/api/v1/llm/models" => FixtureHost.Json("""{"data":[{"id":"fountain-2.0"},{"id":"waterfall-2.0"}]}"""),
                "/api/v1/agents/assets?offset=0&limit=100" => FixtureHost.Json("""{"knowledge_bases":{"items":[{"id":"unselected"}],"has_more":true},"skills":{"items":[{"id":"selected-skill"},{"id":"unselected-skill"}],"has_more":false},"connectors":{"items":[{"ref":"provider:microsoft"}],"has_more":false}}"""),
                "/api/v1/agents/assets?offset=100&limit=100" => FixtureHost.Json("""{"knowledge_bases":{"items":[{"id":"selected-kb"}],"has_more":false}}"""),
                "/api/v1/agents/rag/chat/completions" => FixtureHost.Json(Answer[..^1] + $$""", "citations":[{{citation}}]}"""),
                "/api/v1/agents/connected-research/chat/completions" => FixtureHost.Sse(Delta, $$"""{"choices":[],"citations":[{{citation}}],"sources":["https://example.com/"]}""", "[DONE]"),
                _ => Unexpected(r)
            };
        });
        using var listing = await host.GetAsync("/v1/models", Any);
        var catalog = await Body(listing);
        Assert.Contains(catalog["data"]!.AsArray(), row => (string?)row!["id"] == "anymize/rag" && (string?)row["tags"]![0] == "agent");
        using var rag = await host.PostAsync("/v1/chat/completions", Chat("anymize/rag", ""","agent_model":"fountain-2.0","knowledge_base_ids":["selected-kb"],"skill_ids":["selected-skill"]"""), Any);
        Assert.Equal("chunk-1", (string?)(await Body(rag))["citations"]![0]!["chunk_id"]);
        Assert.Equal("fountain-2.0", (string?)host.Requests.Last().Body!["model"]);
        Assert.Equal("[\"selected-kb\"]", host.Requests.Last().Body!["knowledge_base_ids"]!.ToJsonString());
        Assert.Equal("[\"selected-skill\"]", host.Requests.Last().Body!["skill_ids"]!.ToJsonString());
        var before = host.Requests.Count;
        using var wrong = await host.PostAsync("/v1/chat/completions", Chat("anymize/connected-research", ""","agent_model":"fountain-2.0","connector_ids":["provider:microsoft"]"""), Any);
        Assert.False(wrong.IsSuccessStatusCode);
        Assert.Equal(before, host.Requests.Count);
        using var denied = await host.PostAsync("/v1/chat/completions", Chat("anymize/rag", ""","agent_model":"fountain-2.0","knowledge_base_ids":["missing"]"""), Any);
        Assert.False(denied.IsSuccessStatusCode);
        using var research = await host.PostAsync("/api/chat", """
            {"model":"anymize/connected-research","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"anymize":{"connector_ids":["provider:microsoft"]}}}
            """, Any);
        var wire = await GatewayTests.Success(research);
        Assert.Contains("https://app.anymize.ai/citation/1", wire);
        Assert.Contains("https://example.com/", wire);
        Assert.Equal("waterfall-2.0", (string?)host.Requests.Last().Body!["model"]);
        Assert.Null(host.Requests.Last().Body!["skill_ids"]);
        Assert.Null(host.Requests.Last().Body!["knowledge_base_ids"]);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("synchronous")]
    [InlineData("redacted")]
    [InlineData("failed")]
    [InlineData("not-redacted")]
    public async Task Klartext_returns_final_results_without_exposing_intermediate_or_original_text(string scenario)
    {
        var polls = 0;
        var anonymize = scenario is "redacted" or "not-redacted";
        await using var host = await Start(r =>
        {
            AssertBearer(r, Any);
            if (r.Path == "/api/v1/audio/transcriptions" && scenario == "synchronous")
                return FixtureHost.Json("""{"text":"short","credits_used":2}""");
            if (r.Path == "/api/v1/transcriptions")
            {
                Assert.DoesNotContain("synchronous", r.RawBody!);
                if (anonymize) Assert.Contains("name=anonymize", r.RawBody!);
                return Retry(FixtureHost.Json($$"""{"job_id":"{{Job}}","status":"processing"}""", HttpStatusCode.Accepted));
            }
            if (r.Path != $"/api/v1/transcriptions/{Job}") return Unexpected(r);
            if (Interlocked.Increment(ref polls) == 1) return Retry(FixtureHost.Json("""{"status":"pending","text":null}"""));
            return scenario switch
            {
                "failed" => FixtureHost.Json("""{"status":"failed","error_code":"AUDIO_UNREADABLE"}"""),
                "redacted" => FixtureHost.Json("""{"status":"completed","anonymization_applied":true,"text":"[[person-X]]","original_text":"must-not-escape","segments":[{"text":"must-not-escape"}]}"""),
                "not-redacted" => FixtureHost.Json("""{"status":"completed","anonymization_applied":false,"text":"must-not-escape"}"""),
                _ => FixtureHost.Json("""{"status":"completed","text":"full transcript","duration_ms":1540,"segments":[{"start_ms":0,"end_ms":1540,"speaker":"A","text":"full transcript"}]}""")
            };
        });
        using var form = Audio("anymize/klartext");
        if (anonymize) form.Add(new StringContent("true"), "anonymize");
        if (scenario == "synchronous" || anonymize) form.Add(new StringContent("true"), "synchronous");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Any);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("must-not-escape", wire);
        Assert.Equal(scenario is "failed" or "not-redacted" ? HttpStatusCode.BadGateway : HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(scenario switch { "failed" => "AUDIO_UNREADABLE", "not-redacted" => "did not confirm anonymization", "redacted" => "[[person-X]]", "synchronous" => "short", _ => "full transcript" }, wire);
        Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(scenario == "synchronous" ? 0 : 2, polls);
    }

    [Fact]
    public async Task Klartext_stops_polling_after_the_gateway_request_is_cancelled()
    {
        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/api/v1/transcriptions")
                return Retry(FixtureHost.Json($$"""{"id":"{{Job}}","status":"processing"}""", HttpStatusCode.Accepted));
            if (r.Path != $"/api/v1/transcriptions/{Job}") return Unexpected(r);
            firstPoll.TrySetResult();
            var pending = FixtureHost.Json("""{"status":"pending"}""");
            pending.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return pending;
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = Audio("anymize/klartext") };
        request.Headers.Add(Any.Item1, Any.Item2);
        using var cancellation = new CancellationTokenSource();
        var response = host.Client.SendAsync(request, cancellation.Token);
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Kataleptic_uses_canonical_models_and_only_catalog_declared_http_capabilities()
    {
        const string catalog = """
            {"data":[
              {"id":"moon","canonical_slug":"vendor/moon","endpoints":["/v1/chat/completions"]},
              {"id":"vendor/moon","canonical_slug":"vendor/moon","endpoints":["/v1/chat/completions","/v1/responses","/v1/decisions"],"pricing":{"prompt":"0.000002","completion":"0.000008","input_cache_read":"0.000001"}},
              {"id":"vendor/speech","endpoints":["/v1/audio/speech","/v1/audio/voices"],"pricing":{"input_character":"0.02"}},
              {"id":"vendor/asr","endpoints":["/v1/audio/transcriptions"]},
              {"id":"vendor/paint","endpoints":["/v1/images/generations"]},
              {"id":"vendor/video","endpoints":["/v1/videos"],"pricing":{"video_second":"0.2"}},
              {"id":"vendor/live","endpoints":["/v1/live/sessions","/v1/realtime"]},
              {"id":"vendor/retired","retired":true,"endpoints":["/v1/chat/completions"]}]}
            """;
        var polls = 0;
        await using var host = await Start(r =>
        {
            AssertBearer(r, Kat);
            return r.Path switch
            {
                "/v1/models" => FixtureHost.Json(catalog),
                "/v1/audio/voices" => FixtureHost.Json("""{"voices":[{"ShortName":"en-US-JennyNeural","DisplayName":"Jenny"}]}"""),
                "/v1/chat/completions" when r.Stream => FixtureHost.Sse(Delta, "[DONE]"),
                "/v1/chat/completions" => FixtureHost.Json(Answer),
                "/v1/responses" => FixtureHost.Reply(r),
                "/v1/decisions" => FixtureHost.Json("""{"model":"vendor/moon","answers":[{"type":"predicate","name":"flag","probability":0.9}],"usage":{"input_tokens":4,"output_tokens":0,"total_tokens":4}}"""),
                "/v1/audio/speech" => Binary("audio/mpeg"),
                "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"audio text"}"""),
                "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
                "/v1/videos" => FixtureHost.Json("""{"id":"clip_1","status":"queued"}"""),
                "/v1/videos/clip_1" => FixtureHost.Json(Interlocked.Increment(ref polls) == 1 ? """{"status":"in_progress"}""" : """{"status":"completed","model":"vendor/video"}"""),
                "/v1/videos/clip_1/content" => Binary("video/mp4"),
                _ => Unexpected(r)
            };
        });
        using var listing = await host.GetAsync("/v1/models", Kat);
        var models = (await Body(listing))["data"]!.AsArray();
        var language = Assert.Single(models, row => (string?)row!["id"] == "kataleptic/vendor/moon" && (string?)row["type"] == "language");
        Assert.Equal("0.000002", language!["pricing"]!["input"]!.ToString());
        Assert.Contains(models, row => (string?)row!["id"] == "kataleptic/vendor/moon" && (string?)row["type"] == "decision");
        Assert.Contains(models, row => (string?)row!["id"] == "kataleptic/en-US-JennyNeural" && (string?)row["type"] == "voice");
        Assert.DoesNotContain(models, row => (string?)row!["id"] is "kataleptic/moon" or "kataleptic/vendor/live" or "kataleptic/vendor/retired");
        using var chat = await host.PostAsync("/v1/chat/completions", Chat("kataleptic/moon"), Kat);
        var answered = await Body(chat);
        Assert.Equal("vendor/moon", (string?)host.Requests.Last().Body!["model"]);
        Assert.Equal("provider_stop", (string?)answered["choices"]![0]!["native_finish_reason"]);
        Assert.Equal("fixture", (string?)answered["provider"]);
        Assert.Equal(0.01, (double?)answered["usage"]!["cost"]);
        Assert.Equal(0.01, (double?)answered["metadata"]!["gateway"]!["cost"]);
        using var streamedChat = await host.PostAsync("/v1/chat/completions", Chat("kataleptic/moon", ""","stream":true"""), Kat);
        Assert.Contains("data: [DONE]", await GatewayTests.Success(streamedChat));
        using var responses = await host.PostAsync("/v1/responses", """{"model":"kataleptic/vendor/moon","input":"hi","stream":true}""", Kat);
        Assert.Contains("response.completed", await GatewayTests.Success(responses));
        using var decision = await host.PostAsync("/v1/decisions", """{"model":"kataleptic/moon","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"}]}""", Kat);
        Assert.Equal(0.9, (double?)(await Body(decision))["answers"]![0]!["probability"]);
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"kataleptic/vendor/speech","input":"Hello","voice":"en-US-JennyNeural","sample_rate":8000}""", Kat);
        Assert.True(speech.IsSuccessStatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        Assert.Equal(8000, (int?)host.Requests.Last().Body!["sample_rate"]);
        using var form = Audio("kataleptic/vendor/asr");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Kat);
        Assert.Equal("audio text", (string?)(await Body(transcript))["text"]);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"kataleptic/vendor/paint","prompt":"a triangle"}""", Kat);
        Assert.Equal("AQID", (string?)(await Body(image))["data"]![0]!["b64_json"]);
        using var video = await host.PostAsync("/api/videos", """{"model":"kataleptic/vendor/video","prompt":"waves","resolution":"1280x720","duration":4,"image":{"type":"file","data":"AQID","mediaType":"image/png"}}""", Kat);
        var started = await Body(video);
        var operation = (string)started["operation"]!;
        Assert.Equal("0.2", (string?)started["providerMetadata"]!["kataleptic"]!["catalog_pricing"]!["rates"]!["video_second"]);
        Assert.StartsWith("multipart/form-data", host.Requests.Last().ContentType);
        Assert.Contains("name=input_reference", host.Requests.Last().RawBody);
        using var pending = await host.GetAsync($"/api/videos/{operation}", Kat);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Kat);
        Assert.Equal("AQID", (string?)(await Body(completed))["videos"]![0]!["data"]);
        var before = host.Requests.Count;
        using var noRealtime = await host.PostAsync("/v1/realtime/client_secrets", """{"session":{"model":"kataleptic/vendor/live"}}""", Kat);
        Assert.False(noRealtime.IsSuccessStatusCode);
        Assert.Equal(before, host.Requests.Count);
    }

    [Fact]
    public async Task Aditya_is_stateless_and_preserves_partial_failure_and_final_reasoning_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("api.adityalab.in", r.Host);
            if (r.Path == "/v1/pricing")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return FixtureHost.Json("""{"currency":"INR","per":"1M tokens","models":[{"id":"aditya-latest","input":25,"output":100}]}""");
            }
            AssertBearer(r, Aditya);
            if (r.Path == "/v1/models") return FixtureHost.Json("""{"data":[{"id":"aditya-latest","context_window":32768}]}""");
            if (r.Path != "/v1/chat/completions") return Unexpected(r);
            Assert.Null(r.Body!["conversation_id"]);
            Assert.Null(r.Body["store"]);
            Assert.Null(r.Body["tools"]);
            if (!r.Stream) return FixtureHost.Json(Answer);
            return (string?)r.Body["messages"]![0]!["content"] == "fail"
                ? FixtureHost.Sse(Delta, """{"error":{"message":"The model stopped","type":"provider_error"}}""", "[DONE]")
                : FixtureHost.Sse(Delta, """{"id":"chat_1","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"reasoning_tokens":5,"total_tokens":16}}""", "[DONE]");
        });
        using var listing = await host.GetAsync("/v1/models", Aditya);
        var native = Assert.Single((await Body(listing))["data"]!.AsArray(), row => (string?)row!["id"] == "adityalab/aditya-latest");
        Assert.Null(native!["pricing"]);
        using var chat = await host.PostAsync("/v1/chat/completions", Chat("adityalab/aditya-latest"), Aditya);
        var pricing = (await Body(chat))["providerMetadata"]!["adityalab"]!["pricing"]!;
        Assert.Equal("INR", (string?)pricing["currency"]);
        Assert.Equal("1M tokens", (string?)pricing["per"]);
        Assert.Equal(100, (int?)pricing["output"]);
        using var streamed = await host.PostAsync("/v1/chat/completions", Chat("adityalab/aditya-latest", ",\"stream\":true,\"reasoning_effort\":\"low\""), Aditya);
        var frames = await GatewayTests.Success(streamed);
        var usage = Assert.Single(frames.Split('\n'), line => line.StartsWith("data: ") && line.Contains("reasoning_tokens"));
        var counts = JsonNode.Parse(usage[6..])!["usage"]!;
        Assert.Equal(5, (int?)counts["reasoning_tokens"]);
        Assert.Equal(3, (int?)counts["completion_tokens"]);
        Assert.Equal(16, (int?)counts["total_tokens"]);
        using var translated = await host.PostAsync("/v1/responses", """{"model":"adityalab/aditya-latest","input":"hello"}""", Aditya);
        var translatedUsage = (await Body(translated))["usage"]!;
        Assert.Equal(8, (int?)translatedUsage["output_tokens"]);
        Assert.Equal(5, (int?)translatedUsage["output_tokens_details"]!["reasoning_tokens"]);
        using var failed = await host.PostAsync("/v1/chat/completions", Chat("adityalab/aditya-latest", ""","stream":true""", "fail"), Aditya);
        var partial = await GatewayTests.Success(failed);
        Assert.Contains("hello", partial);
        Assert.Contains("provider_error", partial);
        Assert.EndsWith("data: [DONE]\n\n", partial);
        var before = host.Requests.Count;
        using var stateful = await host.PostAsync("/v1/chat/completions", Chat("adityalab/aditya-latest", ""","providerOptions":{"adityalab":{"conversation_id":"new"}}"""), Aditya);
        Assert.False(stateful.IsSuccessStatusCode);
        Assert.Equal(before, host.Requests.Count);
        Assert.Single(host.Requests, r => r.Path == "/v1/pricing");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAnymize().AddKataleptic().AddAditya().AddStreaikReferences(),
            additionalHttpClients: ["anymize", "kataleptic", "kataleptic-assets", "adityalab"]);

    private static string Chat(string model, string options = "", string prompt = "hello")
        => $$$"""{"model":"{{{model}}}","messages":[{"role":"user","content":"{{{prompt}}}"}]{{{options}}}}""";

    private static MultipartFormDataContent Audio(string model) => new()
    {
        { new StringContent(model), "model" },
        { new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "clip.wav" }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static void AssertBearer(FixtureHost.UpstreamRequest r, (string, string Value) key)
        => Assert.Equal("Bearer " + key.Value, r.Headers["Authorization"]);

    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest r) => throw new InvalidOperationException($"Unexpected upstream route: {r.Host}{r.Path}");

    private static HttpResponseMessage Retry(HttpResponseMessage response)
    {
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
