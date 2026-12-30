using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Streaik.Vercel.Models;

namespace Streaik.Gateway.Tests;

public sealed class ExtractionTests
{
    private const string Route = "/api/extractions";
    private const string Request = """
        {"model":"openai/gpt-5","state":[{"type":"text","text":"A😀"},{"type":"json","value":{"nested":[false,null]}},
         {"type":"file","mediaType":"image/png","filename":"scan.png","data":{"type":"data","data":"AQID"}}],
         "fields":{"Name":{"type":"text","instructions":"Customer name"},"amount":{"type":"number","unit":"USD","decimals":2},
           "day":{"type":"date"},"start":{"type":"time"},"end":{"type":"datetime"},"elapsed":{"type":"duration","unit":"hours"},
           "xs":{"type":"list","items":"number","decimals":1},"missing":{"type":"list","items":"date"}},
         "referenceDate":"2024-02-29","reasoning":"high","maxOutputTokens":1234}
        """;
    private const string Values = """
        {"Name":"","amount":12.346,"day":"2024-02-29","start":"23:59","end":"2024-02-29T22:15:05.001+01:00",
         "elapsed":1.25,"xs":[1.248,3],"missing":[]}
        """;

    [Fact]
    public void V4_round_trip_keeps_required_nulls_and_native_metadata()
    {
        var request = JsonSerializer.Deserialize<ExtractionRequest>(Request)!;
        const string result = """
            {"answers":{"Name":{"value":null,"type":"text","pNull":0.6,"guess":"😀","source":{"type":"text","part":0,"start":1,"end":3}},
             "amount":{"type":"number","value":1.23,"confidence":0},"day":{"type":"date","value":null},"start":{"type":"time","value":"00:00:00"},
             "end":{"type":"datetime","value":"2024-02-29T12:23"},"elapsed":{"type":"duration","value":0},
             "xs":{"type":"list","value":[1.2],"items":[{"confidence":1,"source":{"type":"file","part":2}}]},"missing":{"type":"refusal"}},
             "warnings":[{"type":"deprecated","setting":"legacy","message":"test"}],"usage":{"inputTokens":2},
             "providerMetadata":{"native":{"future":[null,1]}},"response":{"id":"a","modelId":"b","timestamp":"2026-01-01T00:00:00+00:00","headers":{"a":"b"},"body":{"x":true}}}
            """;
        var response = JsonSerializer.Deserialize<ExtractionResponse>(result)!;
        ExtractionValidation.ValidateAnswers(request, response.Answers);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(result), JsonSerializer.SerializeToNode(response,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })));
        var wire = JsonSerializer.SerializeToNode(request, JsonSerializerOptions.Web)!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Request), wire), wire.ToJsonString());
        foreach (var invalid in new[] { result.Replace("\"end\":3", "\"end\":4"), result.Replace("\"part\":2", "\"part\":1"),
            result.Replace("\"confidence\":1", "\"confidence\":2"), result.Replace("[1.2]", "[1.2,2]"), result.Replace("[1.2]", "[1.23]"),
            result.Replace("00:00:00\"}", "24:00:00\"}"), result.Replace("2024-02-29", "2025-02-29"), result.Replace("\"pNull\":0.6", "\"pNull\":-1") })
            Assert.Throws<JsonException>(() => ExtractionValidation.ValidateAnswers(request, JsonSerializer.Deserialize<ExtractionResponse>(invalid)!.Answers));
    }

    [Theory]
    [InlineData("openai/gpt-5", "X-OpenAI-Key", "/v1/responses")]
    [InlineData("anthropic/claude-sonnet-4-6", "X-Anthropic-Key", "/v1/messages")]
    [InlineData("groq/vendor/Model", "X-Groq-Key", "/v1/chat/completions")]
    public async Task Uses_one_native_structured_call_and_returns_typed_values(string model, string key, string path)
    {
        var text = JsonSerializer.Serialize(Values);
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(path switch
        {
            "/v1/responses" => $$$"""{"id":"r","object":"response","created_at":1700000000,"status":"completed","model":"served","output":[{"id":"msg","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":{{{text}}},"annotations":[]}]}],"usage":{"input_tokens":4,"output_tokens":2,"total_tokens":6}}""",
            "/v1/messages" => $$$"""{"id":"r","type":"message","role":"assistant","model":"served","stop_reason":"end_turn","content":[{"type":"text","text":{{{text}}}}],"usage":{"input_tokens":4,"output_tokens":2}}""",
            _ => $$$"""{"id":"r","object":"chat.completion","model":"served","created":1700000000,"choices":[{"index":0,"message":{"role":"assistant","content":{{{text}}}},"finish_reason":"stop"}],"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}"""
        }), compatibleChat: true);
        var input = JsonNode.Parse(Request)!;
        input["model"] = model;
        var provider = model.Split('/')[0];
        input["state"]![0]!["providerOptions"] = new JsonObject { [provider] = new JsonObject { ["part_hint"] = "state-one" } };
        input["providerOptions"] = new JsonObject { [provider] = new JsonObject { ["temperature"] = 0.1 }, ["other"] = new JsonObject { ["other_option"] = 42 } };
        input["headers"] = new JsonObject { ["Authorization"] = "Bearer ignored", [$"x-{provider}-trace"] = "trace" };
        using var response = await host.PostAsync(Route, input.ToJsonString(), (key, "fixture"), ("anthropic-version", "2023-06-01"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        var sent = Assert.Single(host.Requests, r => r.Path.EndsWith(path));
        Assert.False(sent.Stream);
        var payload = sent.Body!;
        Assert.DoesNotContain("Bearer ignored", sent.Headers.Values);
        Assert.DoesNotContain("other_option", payload.ToJsonString());
        Assert.Contains("state-one", payload.ToJsonString());
        Assert.Equal(0.1, (double?)payload["temperature"]);
        if (provider == "openai")
        {
            Assert.Equal("Bearer fixture", sent.Headers["Authorization"]);
            Assert.Equal("trace", sent.Headers["x-openai-trace"]);
        }
        var format = path switch
        {
            "/v1/responses" => payload["text"]!["format"], "/v1/messages" => payload["output_config"]!["format"],
            _ => payload["response_format"]!["json_schema"]
        };
        var schema = format!["schema"]!;
        Assert.Equal(8, schema["required"]!.AsArray().Count);
        Assert.Equal("Customer name", (string?)schema["properties"]!["Name"]!["description"]);
        Assert.Equal(0.01, (double?)schema["properties"]!["amount"]!["multipleOf"]);
        Assert.Equal(2, payload.ToJsonString().Split("Customer name").Length);
        Assert.Contains("2024-02-29", payload.ToJsonString());
        Assert.Contains("AQID", payload.ToJsonString());
        Assert.Contains("nested", payload.ToJsonString());
        Assert.Contains("high", payload.ToJsonString());
        Assert.Contains("1234", payload.ToJsonString());
        var answers = body["answers"]!;
        Assert.True(answers["Name"]!.AsObject().ContainsKey("value"));
        Assert.Null(answers["Name"]!["value"]);
        Assert.Null(answers["missing"]!["value"]);
        Assert.Equal(12.35, (double?)answers["amount"]!["value"]);
        Assert.Equal(1.2, (double?)answers["xs"]!["value"]![0]);
        Assert.Equal(4, (int?)body["usage"]!["inputTokens"]);
        Assert.Equal(2, (int?)body["usage"]!["outputTokens"]);
        Assert.Equal("r", (string?)body["response"]!["id"]);
        Assert.Empty(body["warnings"]!.AsArray());
        Assert.DoesNotContain("fixture", body.ToJsonString());
    }

    [Fact]
    public async Task Native_refusal_covers_every_field_without_synthesizing_answer_metadata()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"r","object":"response","created_at":1700000000,"status":"completed","model":"served",
             "metadata":{"openai":{"future":[null,1]}},"output":[{"id":"m","type":"message","role":"assistant","status":"completed",
               "content":[{"type":"refusal","refusal":"declined"}]}]}
            """));
        using var response = await host.PostAsync(Route, Request, ("X-OpenAI-Key", "fixture"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(8, body["answers"]!.AsObject().Count);
        Assert.All(body["answers"]!.AsObject(), pair => Assert.Equal("""{"type":"refusal"}""", pair.Value!.ToJsonString()));
        Assert.Equal(1, (int?)body["providerMetadata"]!["openai"]!["future"]![1]);
        Assert.Null(body["usage"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task File_variants_remain_ordered_and_field_refusals_do_not_erase_other_answers()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"id":"r","object":"response","created_at":1700000000,"status":"completed","model":"served",
             "output":[{"id":"m","type":"message","role":"assistant","status":"completed","content":[
               {"type":"output_text","text":"{\"x\":{\"type\":\"refusal\"},\"X\":\"ok\"}","annotations":[]}]}]}
            """));
        using var response = await host.PostAsync(Route, """
            {"model":"openai/gpt-5","state":[
              {"type":"file","mediaType":"image/png","data":{"type":"url","url":"data:image/png;base64,AQID"}},
              {"type":"file","mediaType":"application/pdf","data":{"type":"reference","reference":{"openai":"file-selected","other":"file-other"}}},
              {"type":"file","mediaType":"text/plain","filename":"a.txt","data":{"type":"text","text":"abc"}}],
             "fields":{"x":{"type":"date","instructions":["identify",{"key":"day"}]},"X":{"type":"text"}}}
            """, ("X-OpenAI-Key", "fixture"));
        var answers = JsonNode.Parse(await GatewayTests.Success(response))!["answers"]!;
        Assert.Equal("refusal", (string?)answers["x"]!["type"]);
        Assert.Equal("ok", (string?)answers["X"]!["value"]);
        var wire = Assert.Single(host.Requests, r => r.Path.EndsWith("/responses")).Body!.ToJsonString();
        Assert.DoesNotContain("file-other", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("file-selected", wire);
        Assert.Contains("YWJj", wire);
        Assert.True(wire.IndexOf("AQID", StringComparison.Ordinal) < wire.IndexOf("file-selected", StringComparison.Ordinal));
        Assert.True(wire.IndexOf("file-selected", StringComparison.Ordinal) < wire.IndexOf("YWJj", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Credentials_are_not_accepted_inside_SDK_header_options()
    {
        await using var host = await FixtureHost.StartAsync();
        var request = JsonNode.Parse(Request)!;
        request["headers"] = new JsonObject { ["X-OpenAI-Key"] = "not-a-credential", ["Authorization"] = "Bearer ignored" };
        using var response = await host.PostAsync(Route, request.ToJsonString());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Rejects_invalid_arguments_before_provider_io()
    {
        await using var host = await FixtureHost.StartAsync();
        foreach (var state in new[] { "\"shorthand\"", "{}", "null", "[null]", """[{"type":"file","mediaType":"text/plain","data":{"type":"url","url":"https://example.org/a"}}]""" })
        {
            var input = JsonNode.Parse(Request)!;
            input["state"] = JsonNode.Parse(state);
            using var response = await host.PostAsync(Route, input.ToJsonString(), ("X-OpenAI-Key", "fixture"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        foreach (var invalid in new[] { Request.Replace("2024-02-29", "2023-02-29"), Request.Replace("hours", "ticks"),
            Request.Replace("\"decimals\":2", "\"decimals\":7"), Request.Replace("\"items\":\"date\"", "\"items\":\"time\""), Request.Replace("\"Customer name\"", "false") })
        {
            using var response = await host.PostAsync(Route, invalid, ("X-OpenAI-Key", "fixture"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var unsupported = await host.PostAsync(Route, Request.Replace("\"datetime\"", "\"boolean\""), ("X-OpenAI-Key", "fixture"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not JSON")]
    [InlineData("{}")]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"x\":-1}")]
    [InlineData("{\"x\":\"1\"}")]
    public async Task Refusals_are_typed_and_malformed_results_fail_without_retry(string? content)
    {
        var msg = content == null ? "\"refusal\":\"declined\",\"content\":null" : "\"content\":" + JsonSerializer.Serialize(content);
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$$"""
            {"id":"c","object":"chat.completion","model":"vendor/Model","created":1,"choices":[{"index":0,"message":{"role":"assistant",{{{msg}}}},"finish_reason":"stop"}]}
            """), compatibleChat: true);
        using var response = await host.PostAsync(Route, """
            {"model":"groq/vendor/Model","state":[{"type":"text","text":"hi"}],"fields":{"x":{"type":"duration"}}}
            """, ("X-Groq-Key", "fixture"));
        if (content == null) Assert.Equal("refusal", (string?)JsonNode.Parse(await GatewayTests.Success(response))!["answers"]!["x"]!["type"]);
        else Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Single(host.Requests, r => r.Path.EndsWith("/chat/completions"));
    }
}
