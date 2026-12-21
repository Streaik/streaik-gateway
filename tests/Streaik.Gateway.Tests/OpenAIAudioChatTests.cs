using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class OpenAIAudioChatTests
{
    private const string Api = "/api/chat", Responses = "/v1/responses", Chat = "/v1/chat/completions";
    private const string Model = "openai/gpt-audio-1.5";
    private static readonly (string, string) Key = ("X-OpenAI-Key", "fixture");

    [Fact]
    public async Task Api_chat_defaults_to_text_and_maps_wav_without_resolving_links()
    {
        await using var host = await FixtureHost.StartAsync(sent => FixtureHost.Reply(sent));
        using var reply = await host.PostAsync(Api, $$"""
            {"model":"{{Model}}","messages":[{"id":"u","role":"user","parts":[
             {"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"},
             {"type":"file","mediaType":"audio/wav","url":"https://example.test/clip.wav"}]}]}
            """, Key);
        await GatewayTests.Success(reply);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        Assert.Null(sent.Body!["modalities"]);
        Assert.Null(sent.Body["audio"]);
        var content = sent.Body["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("wav", (string?)content[0]!["input_audio"]!["format"]);
        Assert.Equal("AQID", (string?)content[0]!["input_audio"]!["data"]);
        Assert.Contains("https://example.test/clip.wav", (string)content[1]!["text"]!);
    }

    [Theory]
    [InlineData(Api)]
    [InlineData(Responses)]
    public async Task Translated_stream_uses_native_audio_and_emits_playable_mcp_result(string route)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            """{"id":"chat-audio","model":"gpt-audio-1.5","choices":[{"index":0,"delta":{"content":"Hello"}}]}""",
            """{"id":"chat-audio","choices":[{"index":0,"delta":{"audio":{"id":"audio_1","expires_at":4102444800,"data":"AQI=","transcript":"Hel","future":true}}}]}""",
            """{"id":"chat-audio","choices":[{"index":0,"delta":{"audio":{"data":"AwQ=","transcript":"lo"}},"finish_reason":"stop"}]}""", "[DONE]"));
        const string options = """{"openai":{"modalities":["text","audio"],"audio":{"voice":{"id":"voice_fixture"},"format":"pcm16"},"future_option":{"preserve":true}}}""";
        var body = route == Api ? $$"""{"model":"{{Model}}","providerMetadata":{{options}},"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Listen"},{"type":"file","mediaType":"audio/mpeg","url":"data:audio/mpeg;base64,AQID"}]}]}"""
            : $$"""{"model":"{{Model}}","stream":true,"providerOptions":{{options}},"input":[{"role":"user","content":[{"type":"input_text","text":"Listen"},{"type":"input_audio","audio_url":"data:audio/mpeg;base64,AQID"}]}]}""";
        using var reply = await host.PostAsync(route, body, Key);
        var text = await GatewayTests.Success(reply);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("gpt-audio-1.5", (string?)sent.Body!["model"]);
        Assert.Equal("mp3", (string?)sent.Body["messages"]![0]!["content"]![1]!["input_audio"]!["format"]);
        Assert.Equal("AQID", (string?)sent.Body["messages"]![0]!["content"]![1]!["input_audio"]!["data"]);
        Assert.Equal("voice_fixture", (string?)sent.Body["audio"]!["voice"]!["id"]);
        Assert.True((bool?)sent.Body["future_option"]!["preserve"]);
        var events = text.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        JsonNode output;
        if (route == Api)
        {
            var result = Assert.Single(events, node => (string?)node["type"] == "tool-output-available");
            Assert.True((bool?)result["providerExecuted"]);
            output = result["output"]!;
            var history = JsonNode.Parse(body)!;
            history["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = "audio_generation", ["toolCallId"] = result["toolCallId"]!.DeepClone(),
                ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = output.DeepClone()
            }) });
            history["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Again"}]}"""));
            using var replay = await host.PostAsync(Api, history.ToJsonString(), Key);
            await GatewayTests.Success(replay);
            var assistant = host.Requests.Last().Body!["messages"]![1]!;
            Assert.Equal("audio_1", (string?)assistant["audio"]!["id"]);
            Assert.Null(assistant["tool_calls"]);
        }
        else
        {
            var result = Assert.Single(events, node => (string?)node["type"] == "response.output_item.done" && (string?)node["item"]?["type"] == "mcp_call");
            output = result["item"]!["output"]!;
        }
        var audio = output["content"]![0]!;
        Assert.Equal("audio/wav", (string?)audio["mimeType"]);
        byte[] wav = Convert.FromBase64String((string)audio["data"]!);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, wav[44..]);
        var native = output["_meta"]!["openai"]!["audio"]!;
        Assert.Equal("audio_1", (string?)native["id"]);
        Assert.Equal(4102444800L, (long?)native["expires_at"]);
        Assert.Equal("Hello", (string?)native["transcript"]);
        Assert.True((bool?)native["future"]);
    }

    [Theory]
    [InlineData(4102444800L, true)]
    [InlineData(1000L, false)]
    public async Task Responses_batch_preserves_native_receipt_and_replays_id_until_expired(long expiration, bool valid)
    {
        await using var host = await FixtureHost.StartAsync(sent => sent.Body?["modalities"] is not null
            ? FixtureHost.Json($$$$"""{"id":"chat-audio","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":null,"audio":{"id":"audio_1","data":"AQID","expires_at":{{{{expiration}}}},"transcript":"Hello"}}}]}""")
            : FixtureHost.Reply(sent));
        using var first = await host.PostAsync(Responses, $$$$"""{"model":"{{{{Model}}}}","input":"Hello","openai":{"modalities":["text","audio"],"audio":{"voice":"alloy","format":"mp3"}}}""", Key);
        var reply = JsonNode.Parse(await GatewayTests.Success(first))!;
        var receipt = Assert.Single(reply["output"]!.AsArray())!;
        Assert.Equal("mcp_call", (string?)receipt["type"]);
        Assert.Equal("AQID", (string?)receipt["output"]!["content"]![0]!["data"]);
        using var second = await host.PostAsync(Responses, $$"""{"model":"{{Model}}","input":[{"role":"user","content":"Hello"},{{receipt.ToJsonString()}},{"role":"user","content":"Again"}]}""", Key);
        await GatewayTests.Success(second);
        var assistant = host.Requests.Last().Body!["messages"]![1]!;
        Assert.Equal(valid ? "audio_1" : null, (string?)assistant["audio"]?["id"]);
        Assert.Equal(valid ? null : "Hello", (string?)assistant["content"]);
    }

    [Fact]
    public async Task Translation_rejects_nonstreaming_formats_native_chat_stays_passthrough()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            """{"id":"chat-audio","model":"gpt-audio-1.5","choices":[{"index":0,"delta":{"audio":{"id":"audio_1","expires_at":4102444800,"data":"AQI=","transcript":"Hi"}},"finish_reason":"stop"}]}""",
            "[DONE]"));
        const string options = """ "modalities":["text","audio"],"audio":{"voice":"alloy","format":"wav"} """;
        using var invalid = await host.PostAsync(Responses, $$"""{"model":"{{Model}}","stream":true,"input":"Hi",{{options}}}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var native = await host.PostAsync(Chat, $$"""{"model":"{{Model}}","stream":true,"messages":[{"role":"user","content":"Hi"}],{{options}}}""", Key);
        var wire = await GatewayTests.Success(native);
        Assert.Contains("\"expires_at\":4102444800", wire);
        Assert.Contains("\"data\":\"AQI=\"", wire);
        Assert.DoesNotContain("mcp_call", wire);
        Assert.Equal("wav", (string?)Assert.Single(host.Requests).Body!["audio"]!["format"]);
    }
}
