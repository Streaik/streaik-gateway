using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public class ZaiTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Vercel = "/api/chat";
    private const string Agents = "/api/v1/agents";
    private const string Paas = "/api/paas/v4/";
    private const string Cdn = "files.example.com";
    private const long Counter = 9007199254740993;
    private static readonly (string, string) Key = ("X-Zai-Key", "zai-fixture-key");

    [Fact]
    public async Task Catalogue_lists_only_the_requested_GLM_models_and_agent_aliases()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("zai/", await GatewayTests.Success(anonymous));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = (await Read(response))["data"]!.AsArray().OfType<JsonObject>()
            .Where(model => ((string?)model["id"])?.StartsWith("zai/", StringComparison.Ordinal) == true)
            .ToDictionary(model => (string)model["id"]!);
        Assert.Equal(new[] { "zai/agents/general_translation", "zai/agents/slides_glm_agent", "zai/agents/vidu_template_agent",
            "zai/glm-5.2", "zai/glm-5.3", "zai/glm-5.3-flash", "zai/glm-5.3-flashx", "zai/glm-5.4" }, models.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("agent", (string?)models["zai/agents/slides_glm_agent"]["tags"]![0]);
        Assert.Equal(1_000_000, (int?)models["zai/glm-5.4"]["context_window"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.z.ai");
    }

    [Fact]
    public async Task Native_GLM_uses_the_chat_endpoint_and_keeps_raw_fields_and_files()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Paas + "chat/completions", call.Path);
            Assert.Equal("Bearer " + Key.Item2, call.Headers["Authorization"]);
            return FixtureHost.Json("""
                {"id":"c1","model":"glm-5.4","request_id":"native-1","created":1,
                 "choices":[{"index":0,"message":{"role":"assistant","content":"ready","reasoning_content":"plan"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":4,"completion_tokens":3,"total_tokens":7},"future":{"counter":9007199254740993}}
                """);
        });
        using var result = await host.PostAsync(Chat, """
            {"model":"zai/glm-5.4","messages":[{"role":"user","content":[
              {"type":"text","text":"summarize"},{"type":"image_url","image_url":{"url":"https://example.com/a.png"}},
              {"type":"file","file":{"file_data":"https://example.com/a.pdf"}}]}],
             "zai":{"model":"wrong","thinking":{"type":"enabled","clear_thinking":false},"future":{"counter":9007199254740993}}}
            """, Key);
        var json = await Read(result);
        Assert.Equal("plan", (string?)json["choices"]![0]!["message"]!["reasoning_content"]);
        Assert.Equal(Counter, (long?)json["providerMetadata"]!["zai"]!["raw"]!["future"]!["counter"]);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal("glm-5.4", (string?)body["model"]);
        Assert.Equal(false, (bool?)body["thinking"]!["clear_thinking"]);
        Assert.Equal(Counter, (long?)body["future"]!["counter"]);
        Assert.Equal("https://example.com/a.pdf", (string?)body["messages"]![0]!["content"]![2]!["file_url"]!["url"]);
        using var unsupported = await host.PostAsync(Chat, """{"model":"zai/glm-5.1","messages":[{"role":"user","content":"hi"}]}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Native_GLM_stream_keeps_reasoning_tool_deltas_and_usage()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Paas + "chat/completions", call.Path);
            Assert.Equal(true, (bool?)call.Body!["stream"]);
            Assert.Equal(true, (bool?)call.Body!["tool_stream"]);
            return Sse(
                """{"id":"c1","model":"glm-5.3","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"think"}}]}""",
                """{"id":"c1","model":"glm-5.3","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"t1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
                """{"id":"c1","model":"glm-5.3","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":3,"total_tokens":7}}""");
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"zai/glm-5.3","messages":[{"role":"user","content":"hello"}],"stream":true,"zai":{"tool_stream":true}}
            """, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"reasoning_content\":\"think\"", wire);
        Assert.Contains("\"name\":\"lookup\"", wire);
        Assert.Contains("\"total_tokens\":7", wire);
    }

    [Theory]
    [InlineData(Chat, """{"model":"zai/agents/general_translation","messages":[{"role":"user","content":"hello"}],"zai":{"target_lang":"fr","agent_id":"wrong","extra":{"n":9007199254740993}}}""")]
    [InlineData("/v1/messages", """{"model":"zai/agents/general_translation","max_tokens":100,"messages":[{"role":"user","content":"hello"}],"zai":{"target_lang":"fr","extra":{"n":9007199254740993}}}""")]
    [InlineData("/v1/responses", """{"model":"zai/agents/general_translation","input":"hello","zai":{"target_lang":"fr","extra":{"n":9007199254740993}}}""")]
    public async Task Translation_batch_routes_to_the_agent_endpoint_from_existing_contracts(string route, string input)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Agents, call.Path);
            Assert.Equal("general_translation", (string?)call.Body!["agent_id"]);
            Assert.Equal("fr", (string?)call.Body!["custom_variables"]!["target_lang"]);
            Assert.Equal("hello", (string?)call.Body!["messages"]![0]!["content"]![0]!["text"]);
            Assert.Equal(Counter, (long?)call.Body!["extra"]!["n"]);
            Assert.Equal(false, (bool?)call.Body!["stream"]);
            return FixtureHost.Json("""
                {"id":"t1","agent_id":"general_translation","choices":[{"finish_reason":"stop",
                  "messages":{"role":"assistant","content":{"type":"text","text":"Bonjour"}}}],
                 "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2,"total_calls":1}}
                """);
        });
        using var response = await host.PostAsync(route, input, Key);
        Assert.Contains("Bonjour", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Translation_streams_text_and_usage_and_preserves_custom_variables()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Agents, call.Path);
            Assert.Equal(true, (bool?)call.Body!["stream"]);
            var variables = call.Body!["custom_variables"]!;
            Assert.Equal("auto", (string?)variables["source_lang"]);
            Assert.Equal("fr", (string?)variables["target_lang"]);
            Assert.Equal("formal", (string?)variables["strategy_config"]!["general"]!["suggestion"]);
            return Sse(
                """{"id":"t2","choices":[{"messages":[{"content":{"type":"text","text":"Bon"}}]}]}""",
                """{"id":"t2","choices":[{"messages":[{"content":[{"type":"text","text":"jour"}]}],"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5,"total_calls":1}}""");
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"zai/agents/general_translation","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"zai":{"source_lang":"auto","custom_variables":{"target_lang":"fr","strategy_config":{"general":{"suggestion":"formal"}}}}}}
            """, Key);
        var parts = Parts(await GatewayTests.Success(response));
        Assert.Equal("Bonjour", string.Concat(parts.Where(part => (string?)part["type"] == "text-delta").Select(part => (string?)part["delta"])));
        var finish = Assert.Single(parts, part => (string?)part["type"] == "finish");
        Assert.Equal(5, (int?)finish["messageMetadata"]!["usage"]!["totalTokens"]);
        Assert.Equal(1, (int?)finish["messageMetadata"]!["providerMetadata"]!["zai"]!["raw"]!["usage"]!["total_calls"]);
    }

    [Fact]
    public async Task Slide_agent_streams_provider_executed_progress_and_combines_HTML_deltas()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(Agents, call.Path);
            Assert.Equal("slides_glm_agent", (string?)call.Body!["agent_id"]);
            Assert.Equal("slide-thread", (string?)call.Body["conversation_id"]);
            Assert.Equal("Create a slide", (string?)call.Body["messages"]![0]!["content"]![0]!["text"]);
            Assert.Equal(true, (bool?)call.Body["stream"]);
            return Sse(
                """{"id":"s1","conversation_id":"slide-thread","choices":[{"message":[{"phase":"tool","content":[{"type":"object","object":{"tool_name":"insert_page","input":"{}","position":[1],"output":"<html><p>"}}]}]}]}""",
                """{"id":"s1","choices":[{"message":[{"phase":"tool","content":[{"type":"object","object":{"tool_name":"insert_page","output":"Hello</p></html>"}}]}]}]}""",
                """{"id":"s1","choices":[{"finish_reason":"stop","message":[{"phase":"answer","content":[{"type":"text","text":"Finished"}]}]}],"future":9007199254740993}""");
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"zai/agents/slides_glm_agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Create a slide"}]}],
             "providerMetadata":{"zai":{"conversation_id":"slide-thread"}}}
            """, Key);
        var parts = Parts(await GatewayTests.Success(response));
        var tool = Assert.Single(parts, part => (string?)part["toolName"] == "insert_page");
        Assert.Equal(true, (bool?)tool["providerExecuted"]);
        var updates = parts.Where(part => (string?)part["type"] == "tool-output-available" && (string?)part["toolCallId"] == (string?)tool["toolCallId"]).ToArray();
        Assert.Contains(updates, part => (bool?)part["preliminary"] == true);
        Assert.Equal("resource", (string?)updates.Last()["output"]!["content"]![0]!["type"]);
        var file = Assert.Single(parts, part => (string?)part["type"] == "file");
        Assert.Equal("text/html", (string?)file["mediaType"]);
        Assert.Equal("<html><p>Hello</p></html>", Encoding.UTF8.GetString(Convert.FromBase64String(((string)file["url"]!).Split(',')[1])));
        var finish = Assert.Single(parts, part => (string?)part["type"] == "finish");
        Assert.Equal("slide-thread", (string?)finish["messageMetadata"]!["providerMetadata"]!["zai"]!["conversation_id"]);
    }

    [Fact]
    public async Task Vidu_polls_with_the_agent_id_and_downloads_without_credentials()
    {
        await using var host = await Start(call => (call.Host, call.Path) switch
        {
            ("api.z.ai", Agents) => FixtureHost.Json("""{"status":"pending","agent_id":"vidu_template_agent","async_id":"v1"}"""),
            ("api.z.ai", Agents + "/async-result") => FixtureHost.Json("""
                {"status":"success","agent_id":"vidu_template_agent","async_id":"v1","choices":[{"finish_reason":"stop","message":[{
                   "role":"assistant","content":[{"type":"video_url","video_url":"https://files.example.com/effect.mp4?sig=secret"}]}]}],
                 "api_key":"zai-fixture-key","custom":9007199254740993}
                """),
            (Cdn, "/effect.mp4?sig=secret") => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"zai/agents/vidu_template_agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Make it dance"},
              {"type":"file","mediaType":"image/png","url":"https://example.com/frame.png"}]}],"providerMetadata":{"zai":{"template":"bodyshake"}}}
            """, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"preliminary\":true", wire);
        Assert.Contains("data:video/mp4;base64,AQID", wire);
        Assert.Contains(Counter.ToString(), wire);
        Assert.DoesNotContain("sig=secret", wire);
        Assert.DoesNotContain(Key.Item2, wire);
        var submit = Assert.Single(host.Requests, call => call.Path == Agents);
        Assert.Equal("bodyshake", (string?)submit.Body!["custom_variables"]!["template"]);
        Assert.Equal("https://example.com/frame.png", (string?)submit.Body!["messages"]![0]!["content"]![1]!["image_url"]);
        Assert.Null(submit.Body["stream"]);
        var poll = Assert.Single(host.Requests, call => call.Path == Agents + "/async-result");
        Assert.Equal("POST", poll.Method);
        Assert.Equal("v1", (string?)poll.Body!["async_id"]);
        Assert.Equal("vidu_template_agent", (string?)poll.Body!["agent_id"]);
        Assert.Empty(Assert.Single(host.Requests, call => call.Host == Cdn).Headers);
    }

    [Fact]
    public async Task Vidu_failure_closes_provider_activity_without_a_video()
    {
        await using var host = await Start(call => call.Path switch
        {
            Agents => FixtureHost.Json("""{"status":"pending","async_id":"failed-1"}"""),
            Agents + "/async-result" => FixtureHost.Json("""{"status":"failed","async_id":"failed-1","error":{"code":"denied","message":"Video generation failed."}}"""),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"zai/agents/vidu_template_agent","messages":[{"id":"u","role":"user","parts":[
              {"type":"file","mediaType":"image/png","url":"https://example.com/frame.png"}]}],"providerMetadata":{"zai":{"template":"bodyshake"}}}
            """, Key);
        var parts = Parts(await GatewayTests.Success(response));
        Assert.Contains(parts, part => (string?)part["type"] == "tool-output-available" && (bool?)part["output"]?["isError"] == true);
        Assert.Contains(parts, part => (string?)part["finishReason"] == "error");
        Assert.DoesNotContain(parts, part => (string?)part["type"] == "file");
    }

    [Fact]
    public async Task Explicit_media_ids_use_native_endpoints_and_keep_provider_metadata()
    {
        await using var host = await Start(call => (call.Host, call.Path) switch
        {
            ("api.z.ai", Paas + "images/generations") => FixtureHost.Json("""
                {"id":"img-1","data":[{"url":"https://files.example.com/image.png","score":1}],"custom":9007199254740993}
                """),
            ("api.z.ai", Paas + "videos/generations") => FixtureHost.Json("""{"id":"clip-1","task_status":"PROCESSING"}"""),
            ("api.z.ai", Paas + "async-result/clip-1") => FixtureHost.Json("""
                {"id":"clip-1","model":"viduq1-text","task_status":"SUCCESS","video_result":[{"url":"https://files.example.com/clip.mp4"}],"custom":9007199254740993}
                """),
            ("api.z.ai", Paas + "audio/transcriptions") => FixtureHost.Json("""{"text":"transcribed","custom":9007199254740993}"""),
            (Cdn, "/image.png") => Bytes("image/png"),
            (Cdn, "/clip.mp4") => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"zai/glm-image","prompt":"draw","zai":{"quality":"hd","custom":{"tag":true}}}
            """, Key);
        var imageBody = await Read(image);
        Assert.Equal("AQID", (string?)imageBody["data"]![0]!["b64_json"]);
        Assert.Equal(Counter, (long?)imageBody["providerMetadata"]!["zai"]!["raw"]!["custom"]);
        Assert.Equal(true, (bool?)Assert.Single(host.Requests, call => call.Path == Paas + "images/generations").Body!["custom"]!["tag"]);

        using var job = await host.PostAsync("/api/videos", """{"model":"zai/viduq1-text","prompt":"make a clip","providerOptions":{"zai":{"style":"anime"}}}""", Key);
        var token = (string)(await Read(job))["operation"]!;
        using var done = await host.GetAsync("/api/videos/" + token, Key);
        var videoBody = await Read(done);
        Assert.Equal("AQID", (string?)videoBody["videos"]![0]!["data"]);
        Assert.Equal(Counter, (long?)videoBody["providerMetadata"]!["zai"]!["raw"]!["custom"]);
        Assert.Equal("anime", (string?)Assert.Single(host.Requests, call => call.Path == Paas + "videos/generations").Body!["style"]);

        using var asr = await host.PostAsync("/api/transcriptions", """
            {"model":"zai/glm-asr-2512","audio":"AQID","mediaType":"audio/wav","providerOptions":{"zai":{"prompt":"names"}}}
            """, Key);
        var transcript = await Read(asr);
        Assert.Equal("transcribed", (string?)transcript["text"]);
        Assert.Equal(Counter, (long?)transcript["providerMetadata"]!["zai"]!["custom"]);
        Assert.Contains("names", Assert.Single(host.Requests, call => call.Path == Paas + "audio/transcriptions").RawBody);
        Assert.All(host.Requests.Where(call => call.Host == Cdn), call => Assert.Empty(call.Headers));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddZai().AddStreaikReferences(), additionalHttpClients: ["zai", "zai-assets"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static JsonNode[] Parts(string wire) => wire.Split('\n').Select(line => line.TrimEnd('\r'))
        .Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToArray();

    private static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK)
        { Content = new StringContent(string.Concat(frames.Select(frame => "data: " + frame + "\n\n")) + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage Bytes(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(mime);
        return response;
    }
}
