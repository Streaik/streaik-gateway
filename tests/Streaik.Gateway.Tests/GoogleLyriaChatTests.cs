using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class GoogleLyriaChatTests
{
    private const string Model = "google/lyria-4";
    private static readonly (string, string) Key = ("X-Google-Key", "lyria-fixture");

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task Passes_back_the_same_signed_audio_part_via_the_synthetic_tool_result(string path, bool stream)
    {
        var signed = JsonNode.Parse("""{"thoughtSignature":"+/c=","inlineData":{"mimeType":"audio/mp3","data":"SUQz"}}""")!;
        var turn = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/models/lyria-4:generateContent", request.Path);
            Assert.Equal("lyria-fixture", request.Headers["x-goog-api-key"]);
            Assert.Null(request.Body!["previous_interaction_id"]);
            Assert.Null(request.Body["systemInstruction"]);
            Assert.Null(request.Body["tools"]);
            var parts = request.Body["contents"]![0]!["parts"]!.AsArray();
            if (turn++ == 0)
            {
                Assert.Equal("Create a song", (string?)Assert.Single(parts)!["text"]);
            }
            else
            {
                Assert.Equal(2, parts.Count);
                Assert.True(JsonNode.DeepEquals(signed, parts[0]));
                Assert.Equal("Replace the bridge", (string?)parts[1]!["text"]);
            }
            return FixtureHost.Json($$$"""
                {"candidates":[{"finishReason":"STOP","content":{"parts":[{{{signed.ToJsonString()}}},{"text":"Here are the lyrics"}]}}],
                 "usageMetadata":{"promptTokenCount":9,"candidatesTokenCount":0}}
                """);
        }, liveProviders: true);

        using var initial = await host.PostAsync(path, Body(path, stream, "Create a song").ToJsonString(), Key);
        var body = await GatewayTests.Success(initial);
        Assert.Contains("Here are the lyrics", body);
        var wire = stream ? body.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])!).ToArray()
            : [JsonNode.Parse(body)!];
        AssertCost(path, stream, body);
        JsonNode assistant;
        JsonNode result;
        if (path == "/api/chat")
        {
            var chunk = Assert.Single(wire, item => (string?)item["type"] == "tool-output-available");
            Assert.True((bool?)chunk["providerExecuted"]);
            result = chunk["output"]!;
            assistant = new JsonObject { ["id"] = "previous", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolCallId"] = chunk["toolCallId"]!.DeepClone(), ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolName"] = "audio_generation", ["input"] = new JsonObject(), ["output"] = result.DeepClone()
            }) };
        }
        else if (path == "/v1/messages")
        {
            var blocks = stream ? new JsonArray(wire.Where(item => (string?)item["type"] == "content_block_start")
                .Select(item => item["content_block"]!.DeepClone()).ToArray()) : wire[0]["content"]!.AsArray();
            result = Assert.Single(blocks, block => (string?)block?["type"] == "mcp_tool_result")!;
            assistant = new JsonObject { ["role"] = "assistant", ["content"] = blocks.DeepClone() };
        }
        else if (path == "/v1/responses")
        {
            var output = stream ? Assert.Single(wire, item => (string?)item["type"] == "response.completed")["response"]!["output"]! : wire[0]["output"]!;
            assistant = Assert.Single(output.AsArray(), item => (string?)item?["type"] == "mcp_call")!.DeepClone();
            result = assistant["output"]!;
        }
        else
        {
            var mcp = stream ? wire.Select(item => item["choices"]?.AsArray().FirstOrDefault()?["delta"]?["mcp_call"]).Single(item => item is not null)
                : wire[0]["choices"]![0]!["message"]!["mcp_call"];
            assistant = new JsonObject { ["role"] = "assistant", ["content"] = null, ["mcp_call"] = mcp!.DeepClone() };
            result = mcp["output"]!;
        }
        Assert.Equal("audio", (string?)Assert.Single(result["content"]!.AsArray())!["type"]);
        Assert.Equal("audio/mpeg", (string?)result["content"]![0]!["mimeType"]);
        Assert.Equal("SUQz", (string?)result["content"]![0]!["data"]);
        Assert.Equal("+/c=", (string?)result["_meta"]![Model]!["thoughtSignature"]);
        Assert.Null(result["_meta"]![Model]!["inlineData"]!["data"]);
        using var edit = await host.PostAsync(path, Body(path, stream, "Replace the bridge", assistant).ToJsonString(), Key);
        var editBody = await GatewayTests.Success(edit);
        Assert.Contains("Here are the lyrics", editBody);
        AssertCost(path, stream, editBody);
        Assert.Equal(2, turn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_completions_stream_shows_the_fixed_charge_once_with_or_without_usage(bool includeUsage)
    {
        const string path = "/v1/chat/completions";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"candidates":[{"content":{"parts":[{"thoughtSignature":"c2ln","inlineData":{"mimeType":"audio/mpeg","data":"SUQz"}}]}}],
             "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":42}}
            """), liveProviders: true);
        var request = Body(path, true, "Fixture");
        request["stream_options"] = new JsonObject { ["include_usage"] = includeUsage };
        using var response = await host.PostAsync(path, request.ToJsonString(), Key);
        var body = await GatewayTests.Success(response);
        AssertCost(path, true, body);
        var usageFrames = GatewayTests.StreamParts(body).Where(part => part["usage"] is not null);
        if (includeUsage) Assert.Equal(54, (int?)Assert.Single(usageFrames)["usage"]?["total_tokens"]);
        else Assert.Empty(usageFrames);
    }

    [Theory]
    [InlineData("{\"promptFeedback\":{\"blockReason\":\"PROHIBITED_CONTENT\"}}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"RECITATION\"}]}")]
    public async Task Policy_blocks_do_not_deliver_an_empty_song(string output)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(output), liveProviders: true);
        const string path = "/v1/responses";
        using var response = await host.PostAsync(path, Body(path, true, "Create a song").ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain("\"cost\"", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Accepts_inline_instrumental_audio_and_requests_wav()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/models/lyria-4:generateContent", request.Path);
            Assert.Equal("AUDIO_WAV", (string?)request.Body!["generationConfig"]!["responseFormat"]!["audio"]!["mimeType"]);
            Assert.Equal("audio/wav", (string?)request.Body["contents"]![0]!["parts"]![1]!["inlineData"]!["mimeType"]);
            Assert.Equal("UklGRg==", (string?)request.Body["contents"]![0]!["parts"]![1]!["inlineData"]!["data"]);
            return FixtureHost.Json("""{"candidates":[{"content":{"parts":[{"thoughtSignature":"c2ln","inlineData":{"mimeType":"audio/wav","data":"UklGRg=="}}]}}]}""");
        }, liveProviders: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"google/lyria-4","google":{"response_format":{"type":"audio","mime_type":"audio/wav"}},
             "input":[{"role":"user","content":[{"type":"input_text","text":"Arrange this"},
             {"type":"input_file","file_data":"data:audio/wav;base64,UklGRg=="}]}]}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response));
        Assert.Equal("audio/wav", (string?)result!["output"]![0]!["output"]!["content"]![0]!["mimeType"]);
        Assert.Null(result["usage"]);
        Assert.Equal(0.10m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData("""{"role":"user","content":[{"type":"input_text","text":"Edit"},{"type":"input_image","image_url":"data:image/png;base64,AA=="}]}""")]
    [InlineData("""{"type":"mcp_call","id":"mcp_google_lyria_fixture","server_label":"google","name":"audio_generation","status":"completed","output":{"content":[{"type":"audio","mimeType":"audio/mpeg","data":"SUQz"}]}},{"role":"user","content":"Edit"}""")]
    public async Task Rejects_unsupported_media_and_incomplete_signed_history_before_google(string input)
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Unexpected Google request."), liveProviders: true);
        using var response = await host.PostAsync("/v1/responses", $$"""{"model":"google/lyria-4","input":[{{input}}]}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static void AssertCost(string path, bool stream, string body)
    {
        JsonNode? metadata = !stream ? JsonNode.Parse(body)?["metadata"] : path switch
        {
            "/api/chat" => GatewayTests.Part(body, "finish")["messageMetadata"]?["providerMetadata"],
            "/v1/messages" => GatewayTests.Part(body, "message_stop")["metadata"],
            "/v1/responses" => GatewayTests.Part(body, "response.completed")["response"]?["metadata"],
            _ => Assert.Single(GatewayTests.StreamParts(body), part => part["metadata"]?["gateway"]?["cost"] is not null)["metadata"]
        };
        Assert.Equal(0.10m, (decimal?)metadata?["gateway"]?["cost"]);
    }

    private static JsonObject Body(string path, bool stream, string text, JsonNode? assistant = null)
    {
        var request = new JsonObject { ["model"] = Model, ["stream"] = stream };
        var user = new JsonObject { ["role"] = "user", ["content"] = text };
        if (path == "/api/chat") user = new JsonObject { ["id"] = "latest", ["role"] = "user",
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (path == "/v1/messages") request["max_tokens"] = 4096;
        var history = new JsonArray();
        if (assistant is not null) history.Add(assistant);
        history.Add(user);
        request[path == "/v1/responses" ? "input" : "messages"] = history;
        return request;
    }
}
