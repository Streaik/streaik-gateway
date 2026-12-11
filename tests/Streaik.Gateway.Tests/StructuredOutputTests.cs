using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class StructuredOutputTests
{
    private const string Schema = """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""";

    [Theory]
    [InlineData("openai/gpt-5", "X-OpenAI-Key", "/v1/responses", false)]
    [InlineData("openai/gpt-5", "X-OpenAI-Key", "/v1/responses", true)]
    [InlineData("anthropic/claude-sonnet-4-6", "X-Anthropic-Key", "/v1/messages", false)]
    [InlineData("groq/vendor/Model", "X-Groq-Key", "/v1/chat/completions", false)]
    [InlineData("groq/vendor/Model", "X-Groq-Key", "/v1/chat/completions", true)]
    public async Task ApiChat_Translates_The_Format_And_Preserves_Effort(string model, string header, string protocol, bool legacy)
    {
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Reply(request with { Path = protocol }), compatibleChat: true);
        var format = JsonNode.Parse($$"""{"type":"json_schema","name":"answer","description":"An answer","schema":{{Schema}},"strict":true}""")!;
        var body = Body(model);
        body["reasoning"] = "high";
        if (legacy)
        {
            var fields = format.DeepClone().AsObject();
            fields.Remove("type");
            body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = fields };
        }
        else body["response_format"] = format.DeepClone();
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), (header, "fixture-key"), ("anthropic-version", "2023-06-01"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Requests, request => request.Path.EndsWith(protocol)).Body!;
        if (protocol == "/v1/responses")
        {
            Assert.True(JsonNode.DeepEquals(format, sent["text"]!["format"]));
            Assert.Equal("high", (string?)sent["reasoning"]!["effort"]);
        }
        else if (protocol == "/v1/messages")
        {
            var output = sent["output_config"]!;
            Assert.Equal("high", (string?)output["effort"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""{"type":"json_schema","schema":{{Schema}}}"""), output["format"]));
        }
        else
        {
            Assert.Equal("high", (string?)sent["reasoning_effort"]);
            var wrapper = sent["response_format"]!;
            Assert.Equal("json_schema", (string?)wrapper["type"]);
            var expected = format.DeepClone().AsObject();
            expected.Remove("type");
            Assert.True(JsonNode.DeepEquals(expected, wrapper["json_schema"]));
        }
    }

    [Fact]
    public async Task ApiChat_Rejects_Malformed_Flat_Schema()
    {
        await using var host = await FixtureHost.StartAsync();
        var body = Body("openai/gpt-5");
        body["response_format"] = JsonNode.Parse("""{"type":"json_schema","schema":{}}""");
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("X-OpenAI-Key", "fixture-key"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/responses"));
    }

    private static JsonObject Body(string model) => JsonNode.Parse($$"""
        {"model":"{{model}}","messages":[{"id":"test","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
        """)!.AsObject();
}
