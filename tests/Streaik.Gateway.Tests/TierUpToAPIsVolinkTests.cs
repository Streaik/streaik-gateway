using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class TierUpToAPIsVolinkTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Images = "/v1/images/generations", Edits = "/v1/images/edits", Speech = "/v1/audio/speech";
    private const string Raw = """{"values":[null,false,9007199254740993],"object":{"feature":true}}""";
    private const string VolinkModels = """
        {"data":[{"id":"vendor/Model","type":"language","name":"Volink Chat","context_window":32000,"max_completion_tokens":4096,"created":1700000000},
                 {"id":"vendor/Paint","type":"image"},{"id":"vendor/Reader","type":"tts","tags":["voice"]},{"id":"systemone","type":"decisions"},
                 {"id":"vendor/tts-v2"},{"missing_id":true}]}
        """;

    [Fact]
    public async Task Discovers_static_TierUp_and_live_ToAPIs_and_Volink_models_with_key_isolation()
    {
        await using var host = await Start();
        using var response = await host.GetAsync("/v1/models", Key("tierup"), Key("toapis"), Key("volink"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(4, models.Keys.Count(id => id.StartsWith("tierup/", StringComparison.Ordinal)));
        Assert.Equal(0.0000015m, (decimal?)models["tierup/tierup-balance"]!["pricing"]!["input"]);
        Assert.Equal("fixture", (string?)models["toapis/vendor/Model"]!["owned_by"]);
        Assert.Equal("language", (string?)models["toapis/vendor/Model"]!["type"]);
        Assert.Equal("decision", (string?)models["volink/systemone"]!["type"]);
        Assert.Equal("speech", (string?)models["volink/vendor/tts-v2"]!["type"]);
        Assert.Equal("image", (string?)models["volink/vendor/Paint"]!["type"]);
        Assert.Equal(4096, (int?)models["volink/vendor/Model"]!["max_tokens"]);
        Assert.Equal("voice", (string?)models["volink/vendor/Reader"]!["tags"]![0]);
        Assert.Equal(2, host.Requests.Count);
        Assert.Contains(host.Requests, request => request.Host == "toapis.com" && request.Headers["Authorization"] == "Bearer fixture-toapis");
        Assert.Contains(host.Requests, request => request.Host == "api.volink.org" && request.Headers["Authorization"] == "Bearer fixture-volink");

        using var second = await host.GetAsync("/v1/models", ("X-Volink-Key", "other-volink"));
        var other = (await Body(second))["data"]!.AsArray();
        Assert.Equal("volink/other-model", (string?)Assert.Single(other)!["id"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("tierup", Chat, Chat, false)]
    [InlineData("tierup", Chat, Chat, true)]
    [InlineData("tierup", Responses, Chat, false)]
    [InlineData("tierup", Responses, Chat, true)]
    [InlineData("tierup", Messages, Chat, false)]
    [InlineData("tierup", Messages, Chat, true)]
    [InlineData("tierup", Vercel, Chat, true)]
    [InlineData("toapis", Chat, Chat, false)]
    [InlineData("toapis", Chat, Chat, true)]
    [InlineData("toapis", Responses, Responses, false)]
    [InlineData("toapis", Responses, Responses, true)]
    [InlineData("toapis", Messages, Messages, false)]
    [InlineData("toapis", Messages, Messages, true)]
    [InlineData("toapis", Vercel, Chat, true)]
    [InlineData("volink", Chat, Chat, false)]
    [InlineData("volink", Chat, Chat, true)]
    [InlineData("volink", Responses, Responses, false)]
    [InlineData("volink", Responses, Responses, true)]
    [InlineData("volink", Messages, Messages, false)]
    [InlineData("volink", Messages, Messages, true)]
    [InlineData("volink", Vercel, Responses, true)]
    public async Task Text_routes_keep_their_upstream_dialect_and_preserve_native_json(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start();
        var nativeModel = provider == "tierup" ? "tierup-balance" : "vendor/Model";
        var request = GatewayTests.Request(route, $"{provider}/{nativeModel}", stream);
        var options = new JsonObject { ["native_request"] = JsonNode.Parse(Raw), ["model"] = "overridden", ["stream"] = !stream, ["authorization"] = "no" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else if (route == upstream) request["providerOptions"] = new JsonObject { [provider] = options, ["unrelated"] = new JsonObject { ["wrong"] = true } };
        else request[provider] = options;
        if (provider == "tierup" && route == Chat) { request["tools"] = new JsonArray(); request["tool_choice"] = "auto"; }
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), ("X-Unrelated-Key", "unrelated"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests, item => item.Path != "/v1/models");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(nativeModel, (string?)sent.Body!["model"]);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal(Raw, sent.Body["native_request"]!.ToJsonString());
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["wrong"]);
        Assert.False(sent.Headers.ContainsKey(Key(provider).Item1));
        if (provider == "tierup")
        {
            Assert.Null(sent.Body["tools"]);
            Assert.Null(sent.Body["tool_choice"]);
        }
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task TierUp_prices_usage_when_the_provider_reports_it_after_the_finish_chunk()
    {
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"revision","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"revision","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11},"native_tail":[null,false]}""", "[DONE]"));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "tierup/tierup-balance", true).ToJsonString(), Key("tierup"));
        var frames = (await GatewayTests.Success(response)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var tail = Assert.Single(frames, frame => frame["usage"] is not null);
        Assert.Equal(0.0000345m, (decimal?)tail["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("[null,false]", tail["native_tail"]!.ToJsonString());
    }

    [Fact]
    public async Task Volink_images_keep_native_options_metadata_json_references_and_partial_SSE()
    {
        await using var host = await Start();
        using var batch = await host.PostAsync("/api/images", $$$$"""
            {"model":"volink/vendor/Paint","prompt":"paint","providerOptions":{"volink":{"native_request":{{{{Raw}}}}}}}
            """, Key("volink"));
        var result = await Body(batch);
        Assert.Contains("AQID", result["images"]![0]!.ToString());
        Assert.Equal(Raw, result["providerMetadata"]?["volink"]?["native_result"]?.ToJsonString());
        Assert.Equal(Raw, Assert.Single(host.Requests).Body!["native_request"]!.ToJsonString());

        using var edit = await host.PostAsync(Edits, $$$"""
            {"model":"volink/vendor/Paint","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],
             "mask":{"image_url":"https://example.test/mask.png"},"stream":true,"volink":{"native_request":{{{Raw}}}}}
            """, Key("volink"));
        var wire = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.partial_image", wire);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("9007199254740993", wire);
        var sent = host.Requests.Last();
        Assert.Equal(Edits, sent.Path);
        Assert.True(sent.Stream);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body!["images"]![0]!["image_url"]);
        Assert.Equal("https://example.test/mask.png", (string?)sent.Body["mask"]!["image_url"]);
        Assert.Equal(Raw, sent.Body["native_request"]!.ToJsonString());
    }

    [Theory]
    [InlineData("vendor/Paint", Images, "data:image/png;base64,AQID")]
    [InlineData("vendor/Reader", Speech, "data:audio/mpeg;base64,AQID")]
    public async Task Volink_Vercel_chat_uses_live_media_model_types(string model, string upstream, string expected)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, $"volink/{model}", true).ToJsonString(), Key("volink"));
        Assert.Contains(expected, await GatewayTests.Success(response));
        Assert.Equal(new[] { "/v1/models", upstream }, host.Requests.Select(item => item.Path));
    }

    [Fact]
    public async Task Volink_uploads_image_edits_as_multipart_with_native_field_names()
    {
        await using var host = await Start();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("volink/vendor/Paint"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image[]", "source.png");
        form.Add(new ByteArrayContent([4, 5, 6]) { Headers = { ContentType = new("image/png") } }, "mask", "mask.png");
        using var outbound = new HttpRequestMessage(HttpMethod.Post, Edits) { Content = form };
        var (keyHeader, key) = Key("volink");
        outbound.Headers.Add(keyHeader, key);
        using var response = await host.Client.SendAsync(outbound);
        Assert.Contains("AQID", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Null(sent.Body);
        Assert.Contains("name=\"image[]\"", sent.RawBody);
        Assert.Contains("source.png", sent.RawBody);
        Assert.Contains("mask.png", sent.RawBody);
        Assert.Contains("vendor/Paint", sent.RawBody);
    }

    [Fact]
    public async Task Volink_speech_serves_binary_and_projects_native_streams_with_raw_frames()
    {
        await using var host = await Start();
        using var binary = await host.PostAsync(Speech, """{"model":"volink/vendor/Reader","input":"hello"}""", Key("volink"));
        Assert.Equal(HttpStatusCode.OK, binary.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        Assert.Equal("alloy", (string?)Assert.Single(host.Requests).Body!["voice"]);

        using var native = await host.PostAsync(Speech, """{"model":"volink/vendor/Reader","input":"hello","stream_format":"sse"}""", Key("volink"));
        Assert.Contains("speech.audio.done", await GatewayTests.Success(native));
        using var sdk = await host.PostAsync("/api/speech/stream", $$$$"""
            {"model":"volink/vendor/Reader","text":[{"text":"hel"},{"text":"lo"}],"includeRawChunks":true,
             "providerOptions":{"volink":{"native_request":{{{{Raw}}}}}}}
            """, Key("volink"));
        var wire = await GatewayTests.Success(sdk);
        Assert.Contains("\"type\":\"raw\"", wire);
        Assert.Contains("speech_extension", wire);
        Assert.Contains("9007199254740993", wire);
        var sent = host.Requests.Last();
        Assert.Equal("hello", (string?)sent.Body!["input"]);
        Assert.Equal("sse", (string?)sent.Body["stream_format"]);
        Assert.Equal(Raw, sent.Body["native_request"]!.ToJsonString());
    }

    [Theory]
    [InlineData("/api/decisions", """{"model":"volink/systemone","state":[{"type":"json","value":{"case":1}}],"questions":{"check":{"type":"boolean","instructions":"Is it done?"}}}""", "check")]
    [InlineData("/v1/decisions", """{"model":"volink/systemone","input":"hello","questions":[{"type":"predicate","name":"check","instructions":"Is it done?"}]}""", "question-0")]
    public async Task Volink_SystemOne_maps_boolean_questions_and_preserves_metadata(string path, string request, string id)
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal("/v1/systemone", sent.Path);
            Assert.Equal("systemone", (string?)sent.Body!["model"]);
            Assert.Equal("noul", (string?)sent.Body["questions"]![id]!["type"]);
            Assert.Equal("Is it done?", (string?)sent.Body["questions"]![id]!["instructions"]);
            return FixtureHost.Json($$$"""{"model":"systemone","answers":{"{{{id}}}":{"type":"noul","noul":0.75}},"usage":{"input_tokens":3,"output_tokens":1},"decision_extension":{{{Raw}}}}""");
        });
        using var response = await host.PostAsync(path, request, Key("volink"));
        var result = await Body(response);
        var answer = path.StartsWith("/api/", StringComparison.Ordinal) ? result["answers"]![id] : result["answers"]![0];
        Assert.Equal(0.75, (double?)answer!["probability"]);
        Assert.Equal(Raw, result["providerMetadata"]?["volink"]?["decision_extension"]?.ToJsonString());
    }

    [Fact]
    public async Task Volink_rejects_invalid_SystemOne_probability_distributions()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"systemone","answers":{"pick":{"type":"choice","choice":"b","confidence":0.2,"probabilities":{"a":0.8,"b":0.2}}},"usage":{"input_tokens":2,"output_tokens":1}}
            """));
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"volink/systemone","state":[{"type":"text","text":"hello"}],"questions":{"pick":{"type":"choice","instructions":"Choose","criteria":{"a":"First","b":"Second"}}}}
            """, Key("volink"));
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Volink_restores_OpenAI_choice_values_and_normalizes_weighted_scores()
    {
        await using var host = await Start(sent =>
        {
            var questions = sent.Body!["questions"]!;
            Assert.Equal("true: second", (string?)questions["question-0"]!["criteria"]!["option-1"]);
            Assert.Equal("High", (string?)questions["question-1"]!["criteria"]![2]);
            return FixtureHost.Json("""
                {"model":"systemone","answers":{
                   "question-0":{"type":"choice","choice":"option-1","confidence":0.8,"probabilities":{"option-0":0.2,"option-1":0.8}},
                   "question-1":{"type":"score","score":1.5,"confidence":0.75,"probabilities":{"0":0.0,"1":0.5,"2":0.5},"legend":{"0":"Low","1":"Medium","2":"High"}}
                 },"usage":{"input_tokens":4,"output_tokens":2}}
                """);
        });
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"volink/systemone","input":"case","questions":[
               {"type":"choice","name":"pick","instructions":"Choose","choices":[{"value":"true"},{"value":true,"description":"second"}]},
               {"type":"score","name":"quality","instructions":"Rate","levels":[{"label":"Low"},{"label":"Medium"},{"label":"High"}]}]}
            """, Key("volink"));
        var result = await Body(response);
        Assert.True((bool?)result["answers"]![0]!["choice"]);
        Assert.Equal(0.75, (double?)result["answers"]![1]!["score"]);
        Assert.Equal("High", (string?)result["answers"]![1]!["probabilities"]![2]!["label"]);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply ?? Reply, tierUpToAPIsVolink: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.volink.org", "/v1/models") => FixtureHost.Json(request.Headers["Authorization"] == "Bearer other-volink"
            ? """{"data":[{"id":"other-model"}]}""" : VolinkModels),
        ("api.volink.org", Images or Edits) when request.Stream => ImageStream(request.Path == Edits ? "image_edit" : "image_generation"),
        ("api.volink.org", Images or Edits) => FixtureHost.Json($$"""{"created":1,"output_format":"png","data":[{"b64_json":"AQID"}],"native_result":{{Raw}}}"""),
        ("api.volink.org", Speech) when request.Stream => FixtureHost.Sse(
            $$"""{"type":"speech.audio.delta","audio":"AQID","speech_extension":{{Raw}}}""",
            $$"""{"type":"speech.audio.done","usage":{"input_tokens":2,"output_tokens":1},"speech_extension":{{Raw}}}"""),
        ("api.volink.org", Speech) => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
        _ => FixtureHost.Reply(request)
    };

    private static HttpResponseMessage ImageStream(string type) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""
            event: {{type}}.partial_image
            data: {"partial_image_index":0,"b64_json":"AQID","native_event":{{Raw}}}

            event: {{type}}.completed
            data: {"b64_json":"AQID","output_format":"png","native_event":{{Raw}}}

            """, System.Text.Encoding.UTF8, "text/event-stream")
    };
}
