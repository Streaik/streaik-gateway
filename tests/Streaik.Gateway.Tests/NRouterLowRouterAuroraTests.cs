using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Telemetry;
using Xunit;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class NRouterLowRouterAuroraTests
{
    private const string Chat = "/v1/chat/completions";
    private static readonly (string, string) Nr = ("X-NRouter-Key", "nr-fixture");
    private static readonly (string, string) Low = ("X-LowRouter-Key", "low-fixture");
    private static readonly (string, string) Aur = ("X-Aurora-Key", "atp_fixture");
    private const string Models = """
        {"data":[{"id":"nrouter/auto","nrouter_endpoints":["/v1/chat/completions","/v1/messages","/v1/responses"]},
        {"id":"a/b","nrouter_endpoints":["/v1/chat/completions","/v1/images/generations","/v1/embeddings","/v1/decisions"]},
        {"id":"audio","nrouter_endpoints":["/v1/audio/transcriptions","/v1/audio/translations"]},
        {"id":"voice","nrouter_endpoints":["/v1/audio/speech"]},{"id":"movie","nrouter_endpoints":["/v1/videos"]},
        {"id":"legacy","nrouter_endpoints":["/v1/completions"]},{"id":"image-embed","nrouter_endpoints":["/unsupported"]}]}
        """;
    private const string LowModels = """
        {"data":[{"id":"auto/vendor/embedding","modality":"text","endpoints":["/v1/chat/completions","/v1/messages","/v1/responses"]},
        {"id":"p/v/chat","modality":"embedding","endpoints":["/v1/embeddings"],"regions":[{"id":"p/v/chat/se-arn"}]},
        {"id":"gpt-5.5","endpoints":["/v1/files"]}]}
        """;
    private const string Rate = """
        {"id":"org/m","region":"eu","name":"Model","aliases":["old/m"],"context_length":1234,"max_output_tokens":0,
        "pricing":{"prompt":"0.000002","completion":"0.000004","input_cache_read":"0.000001"}}
        """;
    private const string ChatResult = """
        {"id":"c","object":"chat.completion","model":"old/m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
        "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":4},"native_counter":42}}
        """;

    private sealed class Meter : IUsageWriter, IUsageUserIdResolver
    {
        internal readonly ConcurrentQueue<UsageRecord> Records = new();
        private readonly SemaphoreSlim recorded = new(0);
        public string? Resolve(ClaimsPrincipal? principal) => "fixture-user";
        public Task WriteAsync(UsageRecord record, CancellationToken ct)
        {
            Records.Enqueue(record);
            recorded.Release();
            return Task.CompletedTask;
        }

        internal async Task<UsageRecord[]> WaitAsync(int count = 1)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            for (var i = 0; i < count; i++) await recorded.WaitAsync(timeout.Token);
            return Records.ToArray();
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond, Meter? meter = null, bool eu = false)
        => StartAsync(r =>
        {
            var key = r.Host switch
            {
                "api.nrouter.ai" => Nr, "api.lowrouter.ai" => Low, "ai.aur.lu" when !eu => Aur, "eu.ai.aur.lu" when eu => Aur,
                _ => throw new InvalidOperationException(r.Host)
            };
            if (r.Path == "/v1/models" && key == Aur && !r.Headers.ContainsKey("Authorization")) return Json("""{"data":[{"id":"public"}]}""");
            Assert.Equal("Bearer " + key.Item2, r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return Json(key == Nr ? Models : key == Low ? LowModels : "{\"data\":[" + Rate + "]}");
            return respond(r);
        }, configure: s =>
        {
            s.AddNRouter().AddLowRouter().AddAurora().AddStreaikReferences();
            if (meter != null) s.AddSingleton<IUsageWriter>(meter).AddSingleton<IUsageUserIdResolver>(meter).AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((ctx, next) => { ctx.User = new(new ClaimsIdentity([new Claim("sub", "fixture-user")], "fixture")); return next(ctx); }),
        configureHost: builder =>
        {
            builder.Configuration["Providers:aurora:AllowKeylessModelListing"] = "true";
            if (eu) builder.Configuration["Providers:aurora:Region"] = "eu";
        }, fixtureProviderSettings: false, additionalHttpClients: ["nrouter", "nrouter-assets", "lowrouter", "aurora"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage NrReply(HttpResponseMessage response, string status = "exact", string? cost = "0.0012")
    {
        response.Headers.Add("x-nr-cost-status", status);
        response.Headers.Add("x-nr-model", "vendor/served");
        if (cost != null) response.Headers.Add("x-nr-request-cost", cost);
        return response;
    }

    [Fact]
    public async Task NRouter_utilities_use_the_authenticated_native_host_without_public_routes()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials, Keys>().AddNRouter();
        services.AddHttpClient("nrouter").ConfigurePrimaryHttpMessageHandler(() => new UtilityHandler());
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var api = scope.ServiceProvider.GetRequiredService<INRouterOperations>();
        var capabilities = await api.CapabilitiesAsync(default);
        Assert.Equal("nrouter", capabilities.GetProperty("gateway").GetString());
        var model = await api.GetModelAsync("a/b", default);
        Assert.Equal("a/b", model.GetProperty("id").GetString());
        var request = JsonSerializer.Deserialize<MessagesRequest>("""{"model":"a/b","max_tokens":40,"messages":[{"role":"user","content":"hi"}]}""", MessagesJson.Default)!;
        var counts = await api.CountTokensAsync(request, new Dictionary<string, string>(), default);
        Assert.Equal(42, counts.GetProperty("input_tokens").GetInt32());
    }

    private sealed class Keys : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => providerId == "nrouter" ? Nr.Item2 : null;
    }

    private sealed class UtilityHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.nrouter.ai", request.RequestUri!.Host);
            Assert.Equal("Bearer " + Nr.Item2, request.Headers.Authorization?.ToString());
            if (request.RequestUri.AbsolutePath == "/capabilities") return Json("""{"gateway":"nrouter"}""");
            if (request.RequestUri.AbsolutePath == "/v1/models/a/b") return Json("""{"id":"a/b"}""");
            Assert.Equal("/v1/messages/count_tokens", request.RequestUri.AbsolutePath);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Assert.Null(body["max_tokens"]);
            Assert.Null(body["stream"]);
            Assert.Equal("a/b", (string?)body["model"]);
            return Json("""{"input_tokens":42}""");
        }
    }

    [Fact]
    public async Task Header_only_counters_are_used_but_echoed_metadata_cannot_bill_an_unpriced_request()
    {
        await using var host = await Start(r =>
        {
            var response = NrReply(Json("""{"model":"m","id":"c","choices":[],"metadata":{"gateway":{"cost":100},"keep":"yes"}}"""), "unpriced", null);
            response.Headers.Add("x-nr-input-tokens", "8");
            response.Headers.Add("x-nr-output-tokens", "3");
            response.Headers.Add("x-nr-total-tokens", "11");
            return response;
        });
        using var result = await host.PostAsync(Chat, """{"model":"nrouter/nrouter/auto","messages":[{"role":"user","content":"hi"}]}""", Nr);
        var body = await Read(result);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("yes", (string?)body["metadata"]?["keep"]);
        Assert.Equal(11, (int?)body["usage"]?["total_tokens"]);
    }

    [Fact]
    public async Task LowRouter_uses_native_receipt_without_requesting_conversion_or_pricing_the_balance()
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal(Chat, r.Path);
            var reply = Json("""{"model":"p/v/m/se-arn","id":"c","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cost":0.012,"remaining_balance":91},"lowrouter_metadata":{"region":"se-arn","energy_wh":3}}""");
            reply.Headers.Add("x-litellm-response-cost", "0.01324");
            return reply;
        }, meter);
        using var result = await host.PostAsync(Chat, """{"model":"lowrouter/auto/vendor/embedding","messages":[{"role":"user","content":"hi"}]}""", Low);
        var body = await Read(result);
        Assert.Equal(.012m, (decimal?)body["usage"]?["cost"]);
        Assert.Equal(.01324m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
        Assert.Equal(.01324m, Assert.Single(await meter.WaitAsync()).Cost);
    }

    [Fact]
    public async Task Aurora_missing_price_does_not_invalidate_inference_or_create_a_zero_charge()
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => Json(ChatResult),
            "/v1/models/old/m" => Json("""{"message":"model not found"}""", HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var result = await host.PostAsync(Chat, """{"model":"aurora/old/m","messages":[{"role":"user","content":"hi"}]}""", Aur);
        var body = await Read(result);
        Assert.Equal(12, (int?)body["usage"]?["total_tokens"]);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Discovery_is_credential_scoped_and_uses_endpoints_not_model_names()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var tenant = await host.GetAsync("/v1/models", Nr, Low, Aur);
        var rows = (await Read(tenant))["data"]!.AsArray().OfType<JsonObject>().ToList();
        JsonObject One(string id) => Assert.Single(rows, r => (string?)r["id"] == id);
        Assert.Equal("language", (string?)One("nrouter/nrouter/auto")["type"]);
        Assert.Equal(new[] { "decision", "embedding", "image", "language" }, rows.Where(r => (string?)r["id"] == "nrouter/a/b").Select(r => (string)r["type"]!).Order());
        Assert.Equal("translate", (string?)One("nrouter/audio")["tags"]?[0]);
        Assert.Equal("video", (string?)One("nrouter/movie")["type"]);
        Assert.Equal("language", (string?)One("lowrouter/auto/vendor/embedding")["type"]);
        Assert.Equal("embedding", (string?)One("lowrouter/p/v/chat/se-arn")["type"]);
        Assert.DoesNotContain(rows, r => (string?)r["id"] is "lowrouter/gpt-5.5" or "nrouter/image-embed" or "aurora/public");
        Assert.Equal(0.000002m, (decimal?)One("aurora/old/m")["pricing"]?["input"]);
        using var anonymous = await host.GetAsync("/v1/models");
        var unscoped = await GatewayTests.Success(anonymous);
        Assert.Contains("aurora/public", unscoped);
        Assert.DoesNotContain("aurora/old/m", unscoped);
        Assert.DoesNotContain("nrouter/", unscoped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Aurora_resolves_alias_within_scope_and_counts_cached_tokens_once(bool stream)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models/org/m") return Json(Rate);
            Assert.Equal("old/m", (string?)r.Body!["model"]);
            Assert.Equal(stream ? "/v1/completions" : Chat, r.Path);
            if (stream) Assert.Equal(23, (int?)r.Body["prompt"]?[0]?[1]);
            var response = stream ? Sse("""{"id":"c","model":"old/m","choices":[{"index":0,"text":"ok","finish_reason":"stop"}]}""",
                """{"id":"c","model":"old/m","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":4},"native_counter":42}}""", "[DONE]") : Json(ChatResult);
            response.Headers.Add("X-Aurora-Resolved-Model", "org/m");
            return response;
        }, eu: stream);
        using var result = await host.PostAsync(Chat, stream ? """{"model":"aurora/old/m","messages":[],"prompt":[[1,23]],"stream":true}"""
            : """{"model":"aurora/old/m","messages":[{"role":"user","content":"hi"}]}""", Aur);
        var text = await GatewayTests.Success(result);
        Assert.Contains("\"cost\":0.000024", text);
        Assert.Contains("native_counter", text);
        Assert.Contains("aurora/old/m", text);
        Assert.Contains("resolved_model", text);
        Assert.Equal("org/m", result.Headers.GetValues("X-Aurora-Resolved-Model").Single());
    }

    [Theory]
    [InlineData("exact", "0", true)]
    [InlineData("exact", "-1", false)]
    [InlineData("byok", "0.1", false)]
    [InlineData("unpriced", "0.1", false)]
    [InlineData("pending", "0.1", false)]
    public async Task NRouter_only_promotes_settled_nonnegative_headers(string status, string cost, bool billed)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("nrouter/auto", (string?)r.Body!["model"]);
            Assert.Equal("cost", (string?)r.Body["nrouter_optimize"]);
            Assert.Equal("off", r.Headers["x-nr-compress"]);
            return NrReply(Json(ChatResult), status, cost);
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"nrouter/nrouter/auto","messages":[{"role":"user","content":"hi"}],"providerOptions":{"nrouter":{"nrouter_optimize":"cost","model":"wrong"}}}
            """, Nr, ("x-nr-compress", "off"));
        var result = await Read(response);
        Assert.Equal(billed ? 0m : (decimal?)null, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("vendor/served", (string?)result["metadata"]?["nrouter"]?["x-nr-model"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/api/chat")]
    public async Task Stream_settles_on_final_usage_and_preserves_receipt(string route)
    {
        var meter = new Meter();
        await using var host = await Start(r => NrReply(Sse(
            """{"id":"c","model":"vendor/served","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"c","model":"vendor/served","choices":[],"usage":{"prompt_tokens":5,"completion_tokens":1,"total_tokens":6,"cost":0.0012,"cost_status":"exact"}}""", "[DONE]"), "pending", null), meter);
        using var result = await host.PostAsync(route, route == Chat
            ? """{"model":"nrouter/nrouter/auto","messages":[{"role":"user","content":"hi"}],"stream":true}"""
            : """{"model":"nrouter/nrouter/auto","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Nr);
        var text = await GatewayTests.Success(result);
        Assert.Contains("hello", text);
        Assert.Contains("0.0012", text);
        Assert.Equal(.0012m, Assert.Single(await meter.WaitAsync()).Cost);
    }

    [Fact]
    public async Task LowRouter_preserves_native_debit_served_route_and_retention_controls()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/embeddings", r.Path);
            Assert.Equal("alias/docs", (string?)r.Body!["model"]);
            Assert.True((bool?)r.Body["provider"]?["zdr"]);
            return Json("""{"object":"list","model":"p/v/chat/se-arn","data":[{"index":0,"object":"embedding","embedding":"AQID"}],"usage":{"prompt_tokens":4,"total_tokens":4,"cost":0.0005,"remaining_balance":11},"lowrouter_metadata":{"requested_alias":"alias/docs","energy_wh":0.0021}}""");
        });
        using var response = await host.PostAsync("/v1/embeddings", """{"model":"lowrouter/alias/docs","input":[1,2],"encoding_format":"base64","provider":{"zdr":true}}""", Low);
        var result = await Read(response);
        Assert.Equal("lowrouter/p/v/chat/se-arn", (string?)result["model"]);
        Assert.Equal("AQID", (string?)result["data"]?[0]?["embedding"]);
        Assert.Equal(.0005m, (decimal?)result["usage"]?["cost"]);
        Assert.Equal("alias/docs", (string?)result["lowrouter_metadata"]?["requested_alias"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LowRouter_stream_preserves_receipt_on_native_terminal_events(bool messages)
    {
        await using var host = await Start(r => messages ? Sse(MessageStart,
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3},"lowrouter_metadata":{"cost":0.012,"region":"se-arn"}}""", """{"type":"message_stop"}""")
            : Sse("""{"id":"c","model":"p/v/m/se-arn","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cost":0.012},"lowrouter_metadata":{"region":"se-arn"}}""", "[DONE]"));
        using var result = await host.PostAsync(messages ? "/v1/messages" : Chat, """
            {"model":"lowrouter/auto/vendor/embedding","stream":true,"max_tokens":40,"messages":[{"role":"user","content":"hi"}]}
            """, Low);
        var text = await GatewayTests.Success(result);
        Assert.Contains("lowrouter_metadata", text);
        Assert.Contains("se-arn", text);
        Assert.Contains("0.012", text);
        Assert.DoesNotContain("\"gateway\":{\"cost\"", text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_decisions_contracts_preserve_probabilities_and_charge_once(bool sdk)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            Assert.Equal("a/b", (string?)r.Body!["model"]);
            Assert.Equal("Evidence", (string?)r.Body["input"]);
            Assert.Null(r.Body["state"]);
            Assert.Equal("noul", (string?)r.Body["questions"]?["flag"]?["type"]);
            Assert.Equal("[\"billing\",\"general\"]", r.Body["questions"]?["queue"]?["criteria"]?.ToJsonString());
            Assert.Equal("typesafe", (string?)r.Body["nrouter_host"]);
            return NrReply(Json("""
                {"id":"d","model":"a/b","answers":{"flag":{"type":"noul","probability":0.97,"confidence":0.98},
                "queue":{"type":"choice","choice":"general","probabilities":{"billing":0.2,"general":0.8},"confidence":0.75}},
                "usage":{"input_tokens":312,"output_tokens":0,"total_tokens":312,"cached_input_tokens":10}}
                """));
        }, meter);
        using var result = await host.PostAsync(sdk ? "/api/decisions" : "/v1/decisions", sdk ? """
            {"model":"nrouter/a/b","state":[{"type":"text","text":"Evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"},
            "queue":{"type":"choice","instructions":"Route","criteria":{"a":"billing","b":"general"}}},"providerOptions":{"nrouter":{"nrouter_host":"typesafe"}}}
            """ : """
            {"model":"nrouter/a/b","input":"Evidence","questions":[{"name":"flag","type":"predicate","instructions":"Flag?"},
            {"name":"queue","type":"choice","instructions":"Route","choices":[{"value":"billing"},{"value":"general"}]}],"nrouter_host":"typesafe"}
            """, Nr);
        var body = await Read(result);
        var answers = body["answers"]!;
        Assert.Equal(.97, (double?)(sdk ? answers["flag"] : answers[0])?["probability"]);
        if (sdk) Assert.Equal(.8, (double?)answers["queue"]?["probabilities"]?["b"]);
        else Assert.Equal(.8, (double?)answers[1]?["probabilities"]?[1]?["probability"]);
        Assert.Equal(.0012m, (decimal?)body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(10, (int?)body["providerMetadata"]?["nrouter"]?["usage"]?["cached_input_tokens"]);
        Assert.Equal(.0012m, Assert.Single(await meter.WaitAsync()).Cost);
    }

    [Fact]
    public async Task Unverified_decision_variants_are_not_sent()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var score = await host.PostAsync("/v1/decisions", """{"model":"nrouter/a/b","input":"x","questions":[{"type":"score","instructions":"rate","levels":[{"label":"a"},{"label":"b"}]}]}""", Nr);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, score.StatusCode);
        using var image = await host.PostAsync("/v1/decisions", """{"model":"nrouter/a/b","input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/jpeg;base64,AQID"}]}],"questions":[{"type":"predicate","instructions":"ok?"}]}""", Nr);
        Assert.False(image.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Responses_cost_is_taken_from_completed_usage_not_the_pending_header()
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/responses", r.Path);
            return NrReply(Sse("""
                {"type":"response.completed","sequence_number":1,"response":{"id":"resp","object":"response","model":"a/b","status":"completed","created_at":1700000000,"output":[],"usage":{"input_tokens":8,"output_tokens":2,"total_tokens":10,"cost_status":"exact","cost":0.0025}}}
                """), "pending", null);
        }, meter);
        using var result = await host.PostAsync("/v1/responses", """{"model":"nrouter/nrouter/auto","input":"hi","stream":true}""", Nr);
        Assert.Contains("response.completed", await GatewayTests.Success(result));
        Assert.Equal(.0025m, Assert.Single(await meter.WaitAsync()).Cost);
    }

    [Fact]
    public async Task Messages_stream_has_no_settled_cost_and_legacy_chat_uses_native_prompt()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/messages" => NrReply(Reply(r), "pending", null),
            "/v1/completions" when (string?)r.Body?["prompt"] == "continue" => NrReply(Json("""{"model":"legacy","choices":[{"index":0,"text":"yes","finish_reason":"stop"}]}""")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var messages = await host.PostAsync("/v1/messages", """{"model":"nrouter/nrouter/auto","stream":true,"max_tokens":40,"messages":[{"role":"user","content":"hi"}]}""", Nr);
        var text = await GatewayTests.Success(messages);
        Assert.Contains("message_stop", text);
        Assert.DoesNotContain("\"cost\":", text);
        using var legacy = await host.PostAsync(Chat, """{"model":"nrouter/legacy","messages":[{"role":"user","content":"continue"}]}""", Nr);
        Assert.Equal("yes", (string?)(await Read(legacy))["choices"]?[0]?["message"]?["content"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guardrail_error_or_interrupted_stream_is_not_a_completed_request(bool guardrail)
    {
        const string first = """{"id":"c","model":"m","choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":null}]}""";
        await using var host = await Start(r => guardrail ? Sse(first, """{"error":{"code":"guardrail_blocked","message":"blocked"}}""") : Sse(first));
        using var result = await host.PostAsync(Chat, guardrail
            ? """{"model":"nrouter/nrouter/auto","stream":true,"messages":[{"role":"user","content":"hi"}]}"""
            : """{"model":"aurora/old/m","stream":true,"messages":[{"role":"user","content":"hi"}]}""", guardrail ? Nr : Aur);
        var text = await result.Content.ReadAsStringAsync();
        Assert.Contains("partial", text);
        Assert.Contains("error", text);
        Assert.DoesNotContain("\"cost\":", text);
    }

    [Fact]
    public async Task Native_media_routes_preserve_usage_and_only_strip_the_translation_suffix()
    {
        var meter = new Meter();
        await using var host = await Start(r => NrReply(r.Path switch
        {
            "/v1/audio/translations" or "/v1/audio/transcriptions" when r.RawBody!.Contains("audio") && !r.RawBody.Contains("/translate") => Json("""{"text":"hello","usage":{"seconds":3}}"""),
            "/v1/audio/speech" when (string?)r.Body?["voice"] == "v" => Bytes("audio/mpeg"),
            "/v1/images/generations" => Json("""{"created":1,"data":[{"b64_json":"AQID"}],"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5,"native_counter":42}}"""),
            "/v1/embeddings" => Json("""{"model":"a/b","data":[{"index":0,"embedding":[1.25]}],"usage":{"prompt_tokens":8,"total_tokens":8}}"""),
            _ => throw new InvalidOperationException(r.Path)
        }), meter);
        foreach (var suffix in new[] { "", "/translate" })
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("nrouter/audio" + suffix), "model");
            form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
            using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Nr);
            Assert.Equal("hello", (string?)(await Read(transcript))["text"]);
        }
        Assert.Single(host.Requests, r => r.Path == "/v1/audio/translations");
        using var audio = await host.PostAsync("/v1/audio/speech", """{"model":"nrouter/voice","input":"hello","voice":"v"}""", Nr);
        Assert.Equal("audio/mpeg", audio.Content.Headers.ContentType?.MediaType);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"nrouter/a/b","prompt":"draw"}""", Nr);
        Assert.Equal(42, (int?)(await Read(image))["usage"]?["native_counter"]);
        using var embed = await host.PostAsync("/api/embeddings", """{"model":"nrouter/a/b","values":["text"]}""", Nr);
        Assert.Equal(.0012m, (decimal?)(await Read(embed))["providerMetadata"]?["gateway"]?["cost"]);
        var records = await meter.WaitAsync(5);
        Assert.Equal(5, records.Length);
        Assert.All(records, receipt => Assert.Equal(.0012m, receipt.Cost));
    }

    [Fact]
    public async Task Video_failure_is_terminal_and_does_not_download()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => NrReply(Json("""{"id":"job","status":"queued"}""")),
            "/v1/videos/job" => Json("""{"id":"job","status":"failed"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"nrouter/movie","prompt":"wave"}""", Nr);
        using var failed = await host.GetAsync("/api/videos/" + (string?)(await Read(start))["operation"], Nr);
        Assert.Equal("error", (string?)(await Read(failed))["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Video_charges_on_submission_only_and_downloads_after_completion()
    {
        var meter = new Meter();
        int polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" when (int?)r.Body?["seconds"] == 5 => NrReply(Json("""{"id":"job 1","status":"queued"}""")),
            "/v1/videos/job%201" when ++polls == 1 => Json("""{"id":"job 1","status":"processing"}"""),
            "/v1/videos/job%201" => Json("""{"id":"job 1","status":"completed","model":"movie"}"""),
            "/v1/videos/job%201/content" => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        }, meter);
        using var start = await host.PostAsync("/api/videos", """{"model":"nrouter/movie","prompt":"wave","duration":5}""", Nr);
        var body = await Read(start);
        Assert.Equal(.0012m, (decimal?)body["providerMetadata"]?["gateway"]?["cost"]);
        var path = "/api/videos/" + (string?)body["operation"];
        using var pending = await host.GetAsync(path, Nr);
        Assert.Null((await Read(pending))["videos"]);
        using var completed = await host.GetAsync(path, Nr);
        Assert.Equal("AQID", (string?)(await Read(completed))["videos"]?[0]?["data"]);
        Assert.Single(host.Requests, r => r.Path.EndsWith("/content"));
        Assert.Equal(.0012m, Assert.Single(await meter.WaitAsync(), record => record.Cost.HasValue).Cost);
    }

    private static HttpResponseMessage Bytes(string type) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };
}
