using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using Xunit;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class WebvinesViaMorseTests
{
    private const string ChatPath = "/v1/chat/completions", MessagesPath = "/v1/messages", ResponsesPath = "/v1/responses";
    private const string ViaBase = "/_api/inf", ViaModel = "openai/gpt-oss-120b", MorseModel = "moonshotai/kimi-k3";
    private const string Cost = "0.000000123456";
    private static (string, string) Key(string id) => ($"X-{id}-Key", id + "-secret");
    private static string ModelId(string id) => id + "/" + (id == "via" ? ViaModel : MorseModel);

    private sealed class Meter : IUsageWriter, IUsageUserIdResolver
    {
        internal readonly System.Threading.Channels.Channel<UsageRecord> Records = System.Threading.Channels.Channel.CreateUnbounded<UsageRecord>();
        public string Resolve(ClaimsPrincipal? principal) => "fixture-user";
        public Task WriteAsync(UsageRecord record, CancellationToken ct) => Records.Writer.WriteAsync(record, ct).AsTask();
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond, bool configured = false, Meter? meter = null)
        => StartAsync(r =>
        {
            var provider = r.Host switch
            {
                "useviaapi.com" when r.Path.StartsWith(ViaBase + "/v1/", StringComparison.Ordinal) => "via",
                "inference.trymorse.ai" => "morse",
                "ai.webvines.de" => "webvines",
                _ => throw new InvalidOperationException(r.Host + r.Path)
            };
            Assert.False(r.Headers.ContainsKey("X-Provider-Key"));
            if (!r.Path.EndsWith("/models", StringComparison.Ordinal) || provider == "webvines")
                Assert.Equal("Bearer " + Key(provider).Item2, r.Headers["Authorization"]);
            return respond(r);
        }, configure: s =>
        {
            s.AddWebvines().AddVia().AddMorse().AddStreaikReferences();
            if (meter != null) s.AddSingleton<IUsageWriter>(meter).AddSingleton<IUsageUserIdResolver>(meter).AddSingleton<UsageRecorder>();
        }, configureApp: app => app.Use((ctx, next) =>
        {
            ctx.User = new(new ClaimsIdentity([new Claim("sub", "fixture-user")], "fixture"));
            return next(ctx);
        }),
        configureHost: builder =>
        {
            builder.Configuration["Providers:via:AllowKeylessModelListing"] = "true";
            builder.Configuration["Providers:morse:AllowKeylessModelListing"] = "true";
            if (!configured) return;
            builder.Configuration["WEBVINES_AI_KEY"] = Key("webvines").Item2;
            builder.Configuration["VIA_API_KEY"] = Key("via").Item2;
            builder.Configuration["MORSE_API_KEY"] = Key("morse").Item2;
        }, fixtureProviderSettings: false, headerAuth: !configured, additionalHttpClients: ["webvines", "via", "morse"]);

    [Fact]
    public async Task Discovery_keeps_native_ids_tier_limits_and_key_visibility_without_name_guesses()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("ai.webvines.de", "/v1/models") => Json("""{"data":[{"id":"vendor/embedding-name-only"},{"id":"a","type":"embedding"},{"id":"b","type":"chat"}]}"""),
            ("useviaapi.com", ViaBase + "/v1/models") when !r.Headers.ContainsKey("Authorization") => Json("""{"data":[{"id":"openai/gpt-oss-120b"}]}"""),
            ("inference.trymorse.ai", "/v1/models") when r.Headers.ContainsKey("Authorization") => Json("""{"data":[],"aliases":[]}"""),
            ("inference.trymorse.ai", "/v1/models") => Json("""
                {"data":[{"id":"moonshotai/kimi-k3","type":"chat","label":"Kimi K3","context_length":8192,"max_output_tokens":1024,
                "tiers":[{"tier":"anon","price":{"prompt_micros_per_mtok":1000000,"completion_micros_per_mtok":2000000}},
                {"tier":"private","context_tokens":4096,"max_output_tokens":512,"price":{"prompt_micros_per_mtok":3000000,"completion_micros_per_mtok":15000000}}]},
                {"id":"not-chat","type":"embedding","tiers":[{"tier":"private"}]}],
                "aliases":[{"name":"kimi-k3","model":"moonshotai/kimi-k3","tier":"private"},{"name":"sealed","model":"moonshotai/kimi-k3","tier":"e2ee"}]}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var list = await host.GetAsync("/v1/models", Key("webvines"));
        var rows = JsonNode.Parse(await Success(list))!["data"]!.AsArray().OfType<JsonObject>().ToDictionary(row => (string)row["id"]!);
        Assert.Equal("model", (string?)rows["webvines/vendor/embedding-name-only"]["type"]);
        Assert.Equal("embedding", (string?)rows["webvines/a"]["type"]);
        Assert.Equal("language", (string?)rows["webvines/b"]["type"]);
        Assert.Equal("language", (string?)rows[ModelId("via")]["type"]);
        Assert.Null(rows[ModelId("morse")]["pricing"]);
        Assert.Equal(8192, (int?)rows[ModelId("morse")]["context_window"]);
        var alias = rows["morse/kimi-k3"];
        Assert.Equal(4096, (int?)alias["context_window"]);
        Assert.Equal(512, (int?)alias["max_tokens"]);
        Assert.Equal(0.000003m, (decimal?)alias["pricing"]?["input"]);
        Assert.DoesNotContain("morse/sealed", rows.Keys);
        Assert.DoesNotContain("morse/not-chat", rows.Keys);
        using var restricted = await host.GetAsync("/v1/models", Key("morse"));
        Assert.DoesNotContain("morse/", await Success(restricted));
        Assert.Equal(2, host.Requests.Count(r => r.Host == "inference.trymorse.ai"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Webvines_native_embeddings_and_standard_chat_use_only_the_selected_credential(bool configured)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/embeddings" => Json("""{"object":"list","model":"lab/vector","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":3,"total_tokens":3}}"""),
            ChatPath => Reply(r),
            _ => throw new InvalidOperationException(r.Path)
        }, configured);
        (string, string)[] keys = configured ? [] : [Key("webvines"), Key("via")];
        using var embed = await host.PostAsync("/v1/embeddings", """{"model":"webvines/lab/vector","input":["text"]}""", keys);
        Assert.Equal(3, (int?)JsonNode.Parse(await Success(embed))!["usage"]?["total_tokens"]);
        Assert.Equal("lab/vector", (string?)host.Requests.Single().Body?["model"]);
        foreach (var route in new[] { ChatPath, "/api/chat" })
        {
            using var chat = await host.PostAsync(route, Request(route, "webvines/lab/chat", route != ChatPath).ToJsonString(), keys);
            Assert.Contains("hello", await Success(chat));
        }
        Assert.Contains(host.Requests, r => r.Stream && r.Path == ChatPath);
    }

    [Theory]
    [InlineData("via", ChatPath)]
    [InlineData("via", ResponsesPath)]
    [InlineData("via", MessagesPath)]
    [InlineData("morse", ChatPath)]
    [InlineData("morse", ResponsesPath)]
    [InlineData("morse", MessagesPath)]
    public async Task Native_requests_preserve_usage_and_bill_once_with_no_extra_calls(string id, string route)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal((id == "via" ? ViaBase : "") + route, r.Path);
            Assert.Equal(id == "via" ? ViaModel : MorseModel, (string?)r.Body!["model"]);
            if (route == ResponsesPath) Assert.False((bool?)r.Body["store"]);
            if (id == "morse")
            {
                Assert.Equal("tee", (string?)r.Body["provider"]?["min_privacy"]);
                Assert.False((bool?)r.Body["provider"]?["allow_fallbacks"]);
                Assert.Equal("none", (string?)r.Body["privacy_veil"]?["restore"]);
                Assert.Null(r.Body["providerOptions"]);
            }
            var body = route switch
            {
                ChatPath => """{"id":"c","model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"yes"},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6,"prompt_tokens_details":{"cached_tokens":1}}}""",
                MessagesPath => """{"id":"m","type":"message","model":"m","role":"assistant","content":[{"type":"text","text":"yes"}],"stop_reason":"end_turn","usage":{"input_tokens":3,"cache_read_input_tokens":1,"output_tokens":2}}""",
                _ => """{"id":"r","object":"response","model":"m","status":"completed","output":[],"store":false,"usage":{"input_tokens":4,"output_tokens":2,"total_tokens":6,"output_tokens_details":{"reasoning_tokens":1}}}"""
            };
            var result = JsonNode.Parse(body)!;
            result["metadata"] = JsonNode.Parse("""{"gateway":{"cost":999}}""");
            if (id == "morse")
            {
                result["usage"]!["cost"] = 0.000412m;
                result["privacy_veil"] = new JsonObject();
            }
            var response = Json(result.ToJsonString());
            if (id == "via") response.Headers.Add("x-via-cost-usd", Cost);
            return response;
        }, configured: true);
        var request = Request(route, ModelId(id), false);
        if (id == "morse") request["providerOptions"] = JsonNode.Parse("""{"morse":{"provider":{"min_privacy":"tee","allow_fallbacks":false},"privacy_veil":{"report":true,"restore":"none"}}}""");
        using var reply = await host.PostAsync(route, request.ToJsonString());
        var json = JsonNode.Parse(await Success(reply))!;
        Assert.Equal(id == "via" ? 0.000000123456m : 0.000412m, (decimal?)json["metadata"]?["gateway"]?["cost"]);
        if (id == "morse")
        {
            Assert.Equal(.000412m, (decimal?)json["usage"]?["cost"]);
            Assert.NotNull(json["privacy_veil"]);
        }
        Assert.Equal(1, (int?)(route switch
        {
            MessagesPath => json["usage"]?["cache_read_input_tokens"],
            ResponsesPath => json["usage"]?["output_tokens_details"]?["reasoning_tokens"],
            _ => json["usage"]?["prompt_tokens_details"]?["cached_tokens"]
        }));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("via")]
    [InlineData("morse")]
    public async Task Streams_preserve_terminal_usage_and_exact_receipts_on_all_routes(string id)
    {
        var meter = new Meter();
        await using var host = await Start(r =>
        {
            var path = id == "via" ? r.Path[ViaBase.Length..] : r.Path;
            if (path == ResponsesPath) Assert.False((bool?)r.Body!["store"]);
            var data = path switch
            {
                ChatPath => """
                    data: {"id":"c","model":"m","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                    data: {"id":"c","model":"m","choices":[],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,COST}VEIL}
                    """,
                MessagesPath => """
                    data: {"type":"message_start","message":{"id":"m","model":"m","type":"message","role":"assistant","content":[],"usage":{"input_tokens":2,"output_tokens":0}}}

                    data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1,COST}VEIL}

                    data: {"type":"message_stop"}
                    """,
                ResponsesPath => """
                    data: {"type":"response.incomplete","sequence_number":0,"response":{"id":"r","model":"m","object":"response","status":"incomplete","output":[],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3,COST}VEIL}}
                    """,
                _ => throw new InvalidOperationException(path)
            };
            data = data.Replace(",COST", id == "via" ? "" : ",\"cost\":0.000412")
                .Replace("VEIL", id == "via" ? "" : ",\"privacy_veil\":{}") + "\n\n";
            if (id == "via") data += $": via-cost-usd={Cost}\n\n";
            if (path == ChatPath) data += "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data, Encoding.UTF8, "text/event-stream") };
        }, meter: meter);
        foreach (var route in new[] { ChatPath, ResponsesPath, MessagesPath, "/api/chat" })
        {
            var request = Request(route, ModelId(id), true);
            if (route == ChatPath) request["stream_options"] = new JsonObject { ["include_usage"] = true };
            using var reply = await host.PostAsync(route, request.ToJsonString(), Key(id));
            var wire = await Success(reply);
            Assert.Contains(id == "via" ? Cost : "0.000412", wire);
            var record = await meter.Records.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(record.Cost == (id == "via" ? 0.000000123456m : .000412m), $"{route}: {record.Cost}");
            if (route == "/api/chat")
            {
                var metadata = StreamParts(wire).Last(p => (string?)p["type"] == "finish")["messageMetadata"]?["providerMetadata"];
                Assert.Equal(3, (int?)metadata?[id]?["usage"]?["total_tokens"]);
                if (id == "morse") Assert.NotNull(metadata?[id]?["privacy_veil"]);
                continue;
            }
            Assert.Contains("\"usage\"", wire);
            if (id == "morse") Assert.Contains("\"privacy_veil\"", wire);
            Assert.Equal(route == ChatPath, wire.Contains("[DONE]"));
            var last = StreamParts(wire).Last();
            Assert.NotNull((last["response"] ?? last)["metadata"]?["gateway"]?["cost"]);
        }
        Assert.Equal(4, host.Requests.Count);
        Assert.False(meter.Records.Reader.TryPeek(out _));
    }

    [Theory]
    [InlineData("via")]
    [InlineData("morse")]
    public async Task Responses_replay_function_calls_and_results_without_stored_handles(string id)
    {
        await using var host = await Start(r =>
        {
            Assert.False((bool?)r.Body!["store"]);
            Assert.Null(r.Body["previous_response_id"]);
            Assert.Equal("call_a", (string?)r.Body["input"]?[0]?["call_id"]);
            Assert.Equal("done", (string?)r.Body["input"]?[1]?["output"]);
            var response = Json("""{"id":"r","object":"response","model":"m","status":"completed","output":[],"metadata":{"gateway":{"cost":999}},"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}""");
            if (id == "morse") response.Headers.Add("X-Morse-Cost", "0.000000");
            return response;
        });
        var request = Request(ResponsesPath, ModelId(id), false);
        request["input"] = JsonNode.Parse("""
            [{"type":"function_call","name":"lookup","call_id":"call_a","arguments":"{}"},
             {"type":"function_call_output","call_id":"call_a","output":"done"}]
            """);
        using var result = await host.PostAsync(ResponsesPath, request.ToJsonString(), Key(id));
        var body = JsonNode.Parse(await Success(result))!;
        Assert.Equal(id == "morse" ? 0m : (decimal?)null, (decimal?)body["metadata"]?["gateway"]?["cost"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Morse_compatibility_options_preserve_false_and_native_string_prices()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(ChatPath, r.Path);
            Assert.False((bool?)r.Body!["privacy_veil"]);
            Assert.Equal("0.10", (string?)r.Body["provider"]?["max_price"]?["prompt"]);
            Assert.Equal("private", (string?)r.Body["provider"]?["min_privacy"]);
            return Reply(r);
        });
        var request = Request("/api/chat", ModelId("morse"), true);
        request["providerMetadata"] = JsonNode.Parse("""{"morse":{"privacy_veil":false,"provider":{"min_privacy":"private","max_price":{"prompt":"0.10"}}}}""");
        using var result = await host.PostAsync("/api/chat", request.ToJsonString(), Key("morse"));
        Assert.Contains("hello", await Success(result));
    }

    [Theory]
    [InlineData("via")]
    [InlineData("morse")]
    public async Task Native_failure_does_not_retry_or_fall_back(string id)
    {
        await using var host = await Start(_ => Json("""{"error":{"code":"insufficient_balance","message":"Insufficient balance"}}""", HttpStatusCode.PaymentRequired));
        using var result = await host.PostAsync(ChatPath, Request(ChatPath, ModelId(id), false).ToJsonString(), Key(id));
        Assert.Equal(HttpStatusCode.PaymentRequired, result.StatusCode);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("via")]
    [InlineData("morse")]
    public async Task Responses_require_inline_history(string id)
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        foreach (var field in new[] { "\"store\":true", "\"previous_response_id\":\"r\"", "\"background\":true", "\"conversation\":\"c\"" })
        {
            using var reply = await host.PostAsync(ResponsesPath, "{\"model\":\"" + ModelId(id) + "\",\"input\":\"hi\"," + field + "}", Key(id));
            Assert.True((int)reply.StatusCode is 400 or 422);
        }
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Morse_stream_failure_ends_on_error_without_a_success_marker()
    {
        await using var host = await Start(_ => Sse(
            """{"id":"c","model":"m","choices":[{"index":0,"delta":{"content":"hello"}}]}""",
            """{"error":{"code":"upstream_error","type":"server_error","message":"Provider unavailable"}}"""));
        using var result = await host.PostAsync(ChatPath, Request(ChatPath, ModelId("morse"), true).ToJsonString(), Key("morse"));
        var wire = await Success(result);
        Assert.Equal("upstream_error", (string?)StreamParts(wire).Last()["error"]?["code"]);
        Assert.DoesNotContain("[DONE]", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Via_explicit_prompt_uses_prepaid_completions_and_keeps_Fireworks_alias()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(ViaBase + "/v1/completions", r.Path);
            Assert.Equal("accounts/fireworks/models/gpt-oss-120b", (string?)r.Body!["model"]);
            Assert.Equal("go", (string?)r.Body["prompt"]);
            Assert.Null(r.Body["messages"]);
            var reply = Json("""{"id":"c","model":"openai/gpt-oss-120b","choices":[{"index":0,"text":"yes","finish_reason":"stop"}]}""");
            reply.Headers.Add("x-via-cost-usd", "0");
            return reply;
        });
        using var result = await host.PostAsync(ChatPath, """{"model":"via/accounts/fireworks/models/gpt-oss-120b","messages":[],"prompt":"go"}""", Key("via"));
        var body = JsonNode.Parse(await Success(result))!;
        Assert.Equal("yes", (string?)body["choices"]?[0]?["message"]?["content"]);
        Assert.Equal(0m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
    }
}
