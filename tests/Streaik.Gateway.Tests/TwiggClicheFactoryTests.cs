using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.ClicheFactory;
using Streaik.Providers.Twigg;

namespace Streaik.Gateway.Tests;

public sealed class TwiggClicheFactoryTests
{
    private const string Responses = "/v1/responses", Chat = "/v1/chat/completions", Messages = "/v1/messages", Web = "/api/chat";
    private const string ChatId = "01912d4e-9c1a-7b3f-8a21-6f1e2c3d4b5a", RunId = "01912d51-4e7c-7a90-b3d2-8c5f1a0e6742";
    private static readonly (string Name, string Value) TwiggKey = ("X-Twigg-Key", "twigg-fixture-key");
    private static readonly (string Name, string Value) ClicheKey = ("X-ClicheFactory-Key", "cliche-fixture-key");
    private const string Usage = """{"input_tokens":20,"output_tokens":8,"cache_read_tokens":3,"cache_write_tokens":2,"reasoning_tokens":5}""";
    private const string Done = $$"""{"usage":{{Usage}},"cost":"0.012","cost_currency":"USD","stop_reason":"end_turn","model_served":"vendor.wire","pending_tool_calls":[],"server_tools":null,"provider_response_id":null,"compaction":null}""";

    [Fact]
    public async Task Discovery_UsesCatalogueNamesAndIsolatesSavedConfigs()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.twigg.ai" when request.Path == "/api/v1/models" && request.Headers["Authorization"] == "Bearer " + TwiggKey.Value =>
                FixtureHost.Json("""[{"id":"a6623556-80be-40cf-9486-85f75d731446","name":"catalogue/model","display_name":"Twigg Model","context_window":8000,"max_output_tokens":2000}]"""),
            "api.clichefactory.com" when request.Path == "/v1/configs" => request.Headers["X-API-KEY"] == ClicheKey.Value
                ? FixtureHost.Json("""{"configs":[{"config_id":"cfg-invoices","name":"Invoices"},{"config_id":"cfg-invoices","name":"Duplicate"}]}""")
                : FixtureHost.Json("""{"configs":[{"config_id":"cfg-other","name":"Other"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        var empty = await GatewayTests.Success(unconfigured);
        Assert.DoesNotContain("clichefactory/", empty);
        Assert.DoesNotContain("twigg/", empty);
        using var a = await host.GetAsync("/v1/models", TwiggKey, ClicheKey);
        var first = await GatewayTests.Success(a);
        Assert.Contains("twigg/catalogue/model", first);
        Assert.Contains("clichefactory/extract", first);
        Assert.Contains("clichefactory/to-markdown", first);
        Assert.Contains("clichefactory/cfg-invoices", first);
        Assert.DoesNotContain("cfg-other", first);
        Assert.DoesNotContain("Duplicate", first);
        using var b = await host.GetAsync("/v1/models", (ClicheKey.Name, "cliche-other-key"));
        var other = await GatewayTests.Success(b);
        Assert.DoesNotContain("cfg-invoices", other);
        Assert.Contains("clichefactory/cfg-other", other);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    [InlineData(Responses, true)]
    [InlineData(Chat, true)]
    [InlineData(Messages, true)]
    public async Task Twigg_TextAndUsageOnExistingRoutes(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.StartsWith("/api/v1/chats/external/streaik-", request.Path);
            Assert.Equal("Bearer " + TwiggKey.Value, request.Headers["Authorization"]);
            var native = request.Body!;
            Assert.Equal(stream, (bool)native["stream"]!);
            Assert.Equal("demo", (string?)native["model"]);
            Assert.Equal("Hello", (string?)native["input"]![0]!["text"]);
            Assert.StartsWith("streaik-", (string)native["idempotency_key"]!);
            return stream ? Sse(("run", Run()), ("block_start", """{"kind":"reasoning"}"""),
                ("delta", """{"kind":"reasoning","text":"Thinking"}"""), ("block_stop", "{}"), ("block_start", """{"kind":"text"}"""),
                ("delta", """{"kind":"text","text":"Answer"}"""), ("block_stop", "{}"), ("done", Done))
                : FixtureHost.Json(JsonTurn("""[{"type":"reasoning","text":"Thinking"},{"type":"text","text":"Answer"}]"""));
        });
        using var response = await host.PostAsync(route, Prompt(route, "twigg/demo", stream), TwiggKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Answer", result);
        Assert.Contains("Thinking", result);
        Assert.Contains("twigg-session-", result);
        Assert.Contains("0.012", result);
        if (route == Responses && !stream)
        {
            var json = JsonNode.Parse(result)!;
            Assert.Equal(25, (int)json["usage"]!["input_tokens"]!);
            Assert.Equal(8, (int)json["usage"]!["output_tokens"]!);
            Assert.Equal(33, (int)json["usage"]!["total_tokens"]!);
            Assert.Equal(5, (int)json["usage"]!["output_tokens_details"]!["reasoning_tokens"]!);
        }
    }

    [Fact]
    public async Task Twigg_ReplaysProtectedReceiptAcrossRoutesAndBindsItToCredential()
    {
        await using var host = await Start(request =>
        {
            var native = request.Body!;
            if (request.Path.Contains("/external/", StringComparison.Ordinal))
                return FixtureHost.Json(JsonTurn("""[{"type":"tool_call","tool_use_id":"call_native","name":"lookup","arguments":{"id":4}}]""",
                    Done.Replace("end_turn", "tool_use").Replace("[]", """[{"tool_use_id":"call_native","name":"lookup","arguments":{"id":4}}]""")));
            Assert.Equal($"/api/v1/chats/{ChatId}/responses", request.Path);
            Assert.Equal("Different model instructions", (string?)native["system"]);
            Assert.Equal("other-model", (string?)native["model"]);
            var tool = Assert.Single(native["input"]!.AsArray())!;
            Assert.Equal("tool_result", (string?)tool["type"]);
            Assert.Equal("call_native", (string?)tool["tool_use_id"]);
            Assert.Equal("lookup", (string?)tool["tool_name"]);
            Assert.True((bool)tool["is_error"]!);
            return FixtureHost.Json(JsonTurn("""[{"type":"text","text":"Continued"}]""", Done.Replace("\"0.012\"", "null")));
        });
        const string firstBody = """{"model":"twigg/demo","instructions":"First system","input":"Hello","tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}]}""";
        using var first = await host.PostAsync(Responses, firstBody, TwiggKey);
        var json = JsonNode.Parse(await GatewayTests.Success(first))!;
        var receipt = json["output"]!.AsArray().Single(item => (string?)item!["type"] == "mcp_call")!;
        var receiptId = (string)receipt["id"]!;
        var receiptOutput = receipt["output"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : receipt["output"]!.ToJsonString();
        var body = new JsonObject
        {
            ["model"] = "twigg/other-model", ["max_tokens"] = 128, ["system"] = "Different model instructions",
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = "Old prompt" },
                new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "mcp_tool_use", ["id"] = receiptId, ["name"] = "twigg_session", ["server_name"] = "twigg", ["input"] = new JsonObject() },
                    new JsonObject { ["type"] = "mcp_tool_result", ["tool_use_id"] = receiptId, ["content"] = receiptOutput, ["is_error"] = false }) },
                new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "call_native", ["content"] = "not found", ["is_error"] = true }) })
        }.ToJsonString();
        using var wrong = await host.PostAsync(Messages, body, (TwiggKey.Name, "twig-someone-else"));
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Single(host.Requests);
        using var next = await host.PostAsync(Messages, body, TwiggKey);
        var result = JsonNode.Parse(await GatewayTests.Success(next))!;
        Assert.Contains("Continued", result.ToJsonString());
        Assert.Null(result["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Twigg_StableExplicitKeyAndStreamedToolArguments()
    {
        var nativeKeys = new List<string>();
        await using var host = await Start(request =>
        {
            var body = request.Body!;
            nativeKeys.Add(request.Path + (string)body["idempotency_key"]!);
            Assert.Equal("lookup", (string?)body["tools"]![0]!["name"]);
            Assert.Equal("lookup", (string?)body["tool_choice"]!["name"]);
            return Sse(("run", Run()), ("block_start", """{"kind":"tool_call","tool_use_id":"call_native","tool_name":"lookup"}"""),
                ("delta", """{"kind":"tool_input","text":"{\"id\":"}"""), ("delta", """{"kind":"tool_input","text":"4}"}"""), ("block_stop", "{}"),
                ("done", Done.Replace("end_turn", "tool_use").Replace("[]", """[{"tool_use_id":"call_native","tool_name":"lookup"}]""")));
        });
        const string input = """{"model":"twigg/demo","input":"Hello","stream":true,"tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}],"tool_choice":{"type":"function","name":"lookup"},"providerOptions":{"twigg":{"idempotency_key":"stable-user-key"}}}""";
        for (var i = 0; i < 2; i++)
        {
            using var response = await host.PostAsync(Responses, input, TwiggKey);
            var result = await GatewayTests.Success(response);
            Assert.Contains("response.function_call_arguments.delta", result);
            Assert.Contains("call_native", result);
            Assert.Contains("twigg-session-", result);
        }
        Assert.Equal(nativeKeys[0], nativeKeys[1]);
        Assert.DoesNotContain("stable-user-key", nativeKeys[0]);
    }

    [Fact]
    public async Task Twigg_UsesNativeErrorsBeforeAndAfterStreamStart()
    {
        var invocations = 0;
        await using var host = await Start(_ =>
        {
            if (Interlocked.Increment(ref invocations) != 1)
                return Sse(("run", Run()), ("error", """{"code":"provider_unavailable","message":"The upstream model is unavailable."}"""));
            var busy = FixtureHost.Json("""{"error":{"code":"chat_busy","message":"The chat is busy."}}""", HttpStatusCode.Conflict);
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return busy;
        });
        using var rejected = await host.PostAsync(Responses, Prompt(Responses, "twigg/demo", true), TwiggKey);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), rejected.Headers.RetryAfter?.Delta);
        using var failed = await host.PostAsync(Responses, Prompt(Responses, "twigg/demo", true), TwiggKey);
        var stream = await GatewayTests.Success(failed);
        Assert.Contains("response.failed", stream);
        Assert.Contains("provider_unavailable", stream);
        Assert.Contains(RunId, stream);
        Assert.DoesNotContain("twigg-session-", stream);
        Assert.DoesNotContain("response.completed", stream);
    }

    [Fact]
    public async Task Twigg_ChatReceiptReplaysThroughWebWithInlineMedia()
    {
        await using var host = await Start(request =>
        {
            if (!request.Stream) return FixtureHost.Json(JsonTurn("""[{"type":"text","text":"Previous"}]"""));
            Assert.Equal($"/api/v1/chats/{ChatId}/responses", request.Path);
            var prompt = Assert.Single(request.Body!["input"]!.AsArray())!;
            Assert.Equal("New text", (string?)prompt["text"]);
            var media = Assert.Single(prompt["media"]!.AsArray())!;
            Assert.Equal("application/pdf", (string?)media["mime"]);
            Assert.Equal("JVBERg==", (string?)media["data_base64"]);
            Assert.Equal("invoice.pdf", (string?)media["filename"]);
            return Sse(("run", Run()), ("block_start", """{"kind":"refusal"}"""), ("delta", """{"kind":"refusal","text":"Declined."}"""),
                ("block_stop", "{}"), ("done", Done.Replace("end_turn", "refusal")));
        });
        using var first = await host.PostAsync(Chat, Prompt(Chat, "twigg/demo", false), TwiggKey);
        var receipt = JsonNode.Parse(await GatewayTests.Success(first))!["choices"]![0]!["message"]!["twigg"]!;
        var output = receipt["output"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : receipt["output"]!.ToJsonString();
        var web = $$$"""{"model":"twigg/demo","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Old"}]},{"id":"a","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"twigg_session","toolCallId":"{{{(string)receipt["id"]!}}}","state":"output-available","providerExecuted":true,"input":{},"output":{{{output}}}}]},{"id":"u2","role":"user","parts":[{"type":"text","text":"New text"},{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,JVBERg==","filename":"invoice.pdf"}]}]}""";
        using var response = await host.PostAsync(Web, web, TwiggKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Declined.", result);
        Assert.Contains("content-filter", result);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Web, "cfg-invoices")]
    [InlineData(Chat, "extract")]
    [InlineData(Messages, "to-markdown")]
    [InlineData(Responses, "cfg-invoices")]
    public async Task ClicheFactory_ForwardsSingleMultipartAndPreservesNativeResults(string route, string model)
    {
        var markdown = model == "to-markdown";
        await using var host = await Start(request =>
        {
            Assert.Equal("api.clichefactory.com", request.Host);
            Assert.Equal(ClicheKey.Value, request.Headers["X-API-KEY"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal(markdown ? "/v1/to-markdown" : "/v1/extract", request.Path);
            Assert.Contains("invoice.pdf", request.RawBody);
            Assert.Contains("application/pdf", request.RawBody);
            Assert.Contains("%PDF", request.RawBody);
            if (model.StartsWith("cfg-", StringComparison.Ordinal))
            {
                Assert.Contains(model, request.RawBody);
                Assert.DoesNotContain("cfg-ignored", request.RawBody);
            }
            if (!markdown) Assert.Contains("robust", request.RawBody);
            return markdown ? FixtureHost.Json("""{"markdown":"# Invoice","plain_text":"Invoice Plain","meta":{}}""") :
                FixtureHost.Json("""{"status":"partial","result":{"invoice_number":"INV-123"},"validation_errors":["invalid field"],"cost":{"credits_used":40,"pages":1}}""");
        });
        var options = markdown ? """{"conversion_mode":"fast"}""" : model == "extract"
            ? """{"mode":"robust","allow_partial":true,"schema":{"type":"object","properties":{}}}"""
            : """{"mode":"robust","allow_partial":true,"config_id":"cfg-ignored"}""";
        var input = route switch
        {
            Web => $$$"""{"model":"clichefactory/{{{model}}}","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,JVBERg==","filename":"invoice.pdf"}]}],"providerMetadata":{"clichefactory":{{{options}}}}}""",
            Chat => $$$"""{"model":"clichefactory/{{{model}}}","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"invoice.pdf","file_data":"JVBERg=="}}]}],"providerOptions":{"clichefactory":{{{options}}}}}""",
            Messages => $$$"""{"model":"clichefactory/{{{model}}}","max_tokens":128,"messages":[{"role":"user","content":[{"type":"document","title":"invoice.pdf","source":{"type":"base64","media_type":"application/pdf","data":"JVBERg=="}}]}],"providerOptions":{"clichefactory":{{{options}}}}}""",
            _ => $$$"""{"model":"clichefactory/{{{model}}}","input":[{"role":"user","content":[{"type":"input_file","filename":"invoice.pdf","file_data":"JVBERg=="}]}],"providerOptions":{"clichefactory":{{{options}}}}}"""
        };
        using var response = await host.PostAsync(route, input, ClicheKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains(markdown ? "# Invoice" : "INV-123", result);
        Assert.Contains(markdown ? "Invoice Plain" : "credits_used", result);
        if (!markdown) Assert.Contains("invalid field", result);
    }

    [Fact]
    public async Task ClicheFactory_RejectsMultipleDocumentsAndPreservesUpstreamRetryAfter()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("invoice-request", request.Headers["Idempotency-Key"]);
            var rateLimited = FixtureHost.Json("""{"detail":"Please retry later."}""", HttpStatusCode.TooManyRequests);
            rateLimited.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
            return rateLimited;
        });
        const string file = """{"type":"input_file","filename":"invoice.pdf","file_data":"JVBERg=="}""";
        const string many = $$$"""{"model":"clichefactory/cfg-invoices","input":[{"role":"user","content":[{{{file}}},{{{file}}}]}]}""";
        using var invalid = await host.PostAsync(Responses, many, ClicheKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
        const string one = $$$"""{"model":"clichefactory/cfg-invoices","input":[{"role":"user","content":[{{{file}}}]}]}""";
        using var limited = await host.PostAsync(Responses, one, ClicheKey, ("Idempotency-Key", "invoice-request"));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), limited.Headers.RetryAfter?.Delta);
    }

    private static string Prompt(string route, string model, bool stream)
    {
        var streaming = stream ? "true" : "false";
        return route switch
        {
            Web => $$"""{"model":"{{model}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}""",
            Responses => $$"""{"model":"{{model}}","input":"Hello","stream":{{streaming}}}""",
            Messages => $$"""{"model":"{{model}}","max_tokens":128,"messages":[{"role":"user","content":"Hello"}],"stream":{{streaming}}}""",
            _ => $$$"""{"model":"{{{model}}}","messages":[{"role":"user","content":"Hello"}],"stream":{{{streaming}}},"stream_options":{"include_usage":true}}"""
        };
    }

    private static string Run() => $$"""{"chat_id":"{{ChatId}}","run_id":"{{RunId}}","closed_tool_calls":[]}""";
    private static string JsonTurn(string content, string terminal = Done)
        => Run()[..^1] + ",\"content\":" + content + ",\"text\":\"\",\"config_warnings\":[],\"translation_warnings\":[],\"replayed\":false," + terminal[1..];

    private static HttpResponseMessage Sse(params (string Name, string Data)[] frames) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(frames.Select(frame => $"event: {frame.Name}\ndata: {frame.Data}\n\n")), Encoding.UTF8, "text/event-stream") };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddTwigg().AddClicheFactory().AddStreaikReferences(), additionalHttpClients: ["twigg", "clichefactory"]);
}
