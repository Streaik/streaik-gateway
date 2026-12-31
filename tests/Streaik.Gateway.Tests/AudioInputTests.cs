using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AudioInputTests
{
    private const string ApiChat = "/api/chat", Responses = "/v1/responses", Chat = "/v1/chat/completions", Messages = "/v1/messages";
    private const string AudioUrl = "data:audio/mpeg;base64,AQID";

    [Theory]
    [InlineData("openai", "input", "input_text", "input_audio")]
    [InlineData("deepseek", "messages", "text", "input_audio")]
    [InlineData("anthropic", "messages", "text", "document")]
    public async Task Api_chat_projects_inline_audio_in_the_selected_protocol(string provider, string input, string textType, string audioType)
    {
        var request = GatewayTests.Request(ApiChat, $"{provider}/test", true);
        request["messages"] = JsonNode.Parse($$"""
            [{"id":"u","role":"user","parts":[{"type":"text","text":"before"},
             {"type":"file","mediaType":"audio/mpeg","filename":"recording.mp3","url":"{{AudioUrl}}"},
             {"type":"text","text":"after"}]}]
            """);
        await using var host = await FixtureHost.StartAsync(sent => FixtureHost.Reply(provider == "deepseek" ? sent with { Path = Chat } : sent), compatibleChat: true);
        using var reply = await host.PostAsync(ApiChat, request.ToJsonString(), GatewayTests.ChatHeaders(provider, Key(provider)));
        await GatewayTests.Success(reply);
        var parts = AssertParts(Assert.Single(host.Requests).Body![input]!, textType, audioType);
        switch (provider)
        {
            case "openai":
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""{"type":"input_audio","audio_url":"{{AudioUrl}}"}"""), parts[1]));
                break;
            case "deepseek":
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"input_audio","input_audio":{"data":"AQID","format":"mp3"}}"""), parts[1]));
                break;
            case "anthropic":
                Assert.Equal("recording.mp3", (string?)parts[1]!["title"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"type":"base64","data":"AQID","media_type":"audio/mpeg"}"""), parts[1]!["source"]));
                break;
        }
    }

    [Theory]
    [InlineData(Chat, "bananapeel", "banana-peel", "/api/v1/responses", """{"type":"input_audio","input_audio":{"data":"AQID","format":"wav"}}""", "audio/wav")]
    [InlineData(Messages, "carouter", "lab/Model", Messages, """{"type":"document","source":{"type":"base64","data":"AQID","media_type":"audio/ogg"}}""", "audio/ogg")]
    public async Task Native_audio_is_preserved_on_messages_or_translated_on_responses_bridges(string route, string provider, string model, string upstream,
        string audio, string mediaType)
    {
        await using var host = await FixtureHost.StartAsync(sent => FixtureHost.Reply(sent with { Path = upstream == Messages ? Messages : Responses }),
            doublewordBananaPeelCreora: true, caRouterDatabricksDeepInfra: true);
        using var reply = await host.PostAsync(route, $$"""
            {"model":"{{provider}}/{{model}}","max_tokens":24,"messages":[{"role":"user","content":[
             {"type":"text","text":"before"},{{audio}},{"type":"text","text":"after"}]}]}
            """, Key(provider));
        await GatewayTests.Success(reply);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        if (upstream == Messages)
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(audio), sent.Body!["messages"]![0]!["content"]![1]));
            return;
        }
        var parts = AssertParts(sent.Body!["input"]!, "input_text", "input_audio");
        Assert.Equal($"data:{mediaType};base64,AQID", (string?)parts[1]!["audio_url"]);
        Assert.Null(parts[1]!["file_data"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_responses_forwards_audio_and_surfaces_upstream_rejection_without_fallback(bool stream)
    {
        const string error = "This model does not support audio input.";
        const string file = """{"type":"input_audio","file_id":"file_recording"}""";
        const string pcm = """
            {"type":"input_audio","audio_url":"data:audio/pcm;base64,AQID","format":{"type":"audio/pcm","sample_rate":16000},
             "prompt_cache_breakpoint":{"mode":"explicit"},"x_future":true}
            """;
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(
            $$$"""{"error":{"message":"{{{error}}}","type":"invalid_request_error"}}""", HttpStatusCode.BadRequest));
        using var reply = await host.PostAsync(Responses, $$"""
            {"model":"openai/test","stream":{{(stream ? "true" : "false")}},"input":[{"role":"user","content":[{{file}},{{pcm}}]}]}
            """, Key("openai"));
        Assert.Equal(HttpStatusCode.BadRequest, reply.StatusCode);
        Assert.Contains(error, await reply.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Responses, sent.Path);
        var parts = Assert.Single(sent.Body!["input"]!.AsArray())!["content"]!.AsArray();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(file), parts[0]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(pcm), parts[1]));
    }

    [Fact]
    public async Task Api_chat_leaves_audio_support_to_the_selected_responses_provider()
    {
        const string error = "This model does not support audio input.";
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json(
            $$$"""{"error":{"message":"{{{error}}}","type":"invalid_request_error"}}""", HttpStatusCode.BadRequest));
        using var reply = await host.PostAsync(ApiChat, $$"""
            {"model":"openai/test","messages":[{"id":"u","role":"user","parts":[
             {"type":"file","mediaType":"audio/mpeg","url":"{{AudioUrl}}"}]}]}
            """, Key("openai"));
        Assert.Contains(error, await reply.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Responses, sent.Path);
        var part = Assert.Single(sent.Body!["input"]![0]!["content"]!.AsArray())!;
        Assert.Equal("input_audio", (string?)part["type"]);
        Assert.Equal(AudioUrl, (string?)part["audio_url"]);
    }

    private static JsonArray AssertParts(JsonNode input, string textType, string audioType)
    {
        var message = Assert.Single(input.AsArray())!;
        Assert.Equal("user", (string?)message["role"]);
        var parts = message["content"]!.AsArray();
        Assert.Equal(new[] { textType, audioType, textType }, parts.Select(part => (string?)part!["type"]));
        Assert.Equal("before", (string?)parts[0]!["text"]);
        Assert.Equal("after", (string?)parts[2]!["text"]);
        return parts;
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", "fixture-key");
}
