using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LexiCoMia21LibertAITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Models = "/v1/models", Image = "/v1/images/generations", Speech = "/v1/audio/speech", Embed = "/v1/embeddings";
    private const string Native = """{"trace":{"items":[true,null,{"version":2}]},"model":"forged","stream":false,"authorization":"forged","x-api-key":"forged"}""";

    [Fact]
    public async Task Discovery_uses_only_the_selected_credentials_and_preserves_native_model_ids_and_types()
    {
        await using var host = await Start(Reply);
        using var anonymous = await host.GetAsync(Models);
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var configured = await host.GetAsync(Models, Key("lexico"), Key("mia21"), Key("libertai"));
        var catalog = (await Body(configured))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        foreach (var provider in new[] { "lexico", "mia21", "libertai" })
        {
            var request = Assert.Single(host.Requests, request => request.Host == Host(provider));
            Assert.Equal(Models, request.Path);
            AssertCredentials(request, provider);
            Assert.Equal("vendor", (string?)catalog[$"{provider}/vendor/Model"]!["owned_by"]);
            Assert.Equal("language", (string?)catalog[$"{provider}/vendor/Model"]!["type"]);
        }
        Assert.Equal("image", (string?)catalog["libertai/vendor/Draw"]!["type"]);
        Assert.Equal("speech", (string?)catalog["libertai/vendor/Voice"]!["type"]);
        Assert.Equal("embedding", (string?)catalog["libertai/vendor/Embedding"]!["type"]);
    }

    [Theory]
    [InlineData("lexico", Chat, false)]
    [InlineData("lexico", Responses, true)]
    [InlineData("lexico", Messages, false)]
    [InlineData("lexico", Vercel, true)]
    [InlineData("mia21", Chat, true)]
    [InlineData("mia21", Responses, false)]
    [InlineData("mia21", Messages, true)]
    [InlineData("mia21", Vercel, true)]
    [InlineData("libertai", Chat, false)]
    [InlineData("libertai", Responses, true)]
    [InlineData("libertai", Messages, false)]
    [InlineData("libertai", Vercel, true)]
    public async Task Chat_bridges_preserve_provider_fields_in_both_directions(string provider, string route, bool stream)
    {
        await using var host = await Start(Reply);
        var request = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var native = JsonNode.Parse(Native)!;
        if (route is Vercel or Responses)
            request[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = native };
        else request[provider] = native;
        using var reply = await host.PostAsync(route, request.ToJsonString(), Key(provider), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(reply);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, req => req.Path == Chat);
        AssertCredentials(sent, provider);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(native["trace"], sent.Body["trace"]));
        Assert.DoesNotContain("forged", sent.RawBody);
        if (provider == "mia21") Assert.Equal("hello", (string?)sent.Body["messages"]![0]!["content"]);
    }

    [Fact]
    public async Task Mia21_preserves_multimodal_parts_and_opaque_tool_replay_fields()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(Chat, """
            {"model":"mia21/vendor/Model","messages":[
              {"role":"user","content":[{"type":"text","text":"hi","span":{"marker":[1,null]}},{"type":"image_url","image_url":{"url":"https://media.example.com/input.png"}}]},
              {"role":"assistant","tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"},"opaque":{"cursor":[1,null]}}]},
              {"role":"tool","tool_call_id":"call_1","content":"result"}]}
            """, Key("mia21"));
        await GatewayTests.Success(response);
        var messages = Assert.Single(host.Requests).Body!["messages"]!.AsArray();
        Assert.Equal(1, (int?)messages[0]!["content"]![0]!["span"]!["marker"]![0]);
        Assert.Equal("image_url", (string?)messages[0]!["content"]![1]!["type"]);
        Assert.Equal(1, (int?)messages[1]!["tool_calls"]![0]!["opaque"]!["cursor"]![0]);
        Assert.Equal("call_1", (string?)messages[2]!["tool_call_id"]);
    }

    [Fact]
    public async Task LibertAI_returns_embeddings_on_both_routes_with_native_metadata()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/embeddings", """
            {"model":"libertai/vendor/Embedding","values":["text"],"providerOptions":{"libertai":{"trace":{"value":[2,null]},"input":"forged"}}}
            """, Key("libertai"));
        var result = await Body(sdk);
        Assert.Equal(0.25, (double?)result["embeddings"]![0]![0]);
        Assert.Null(result["response"]!["body"]!["trace"]!["stages"]![1]);
        Assert.Equal(1, (int?)result["response"]!["body"]!["trace"]!["stages"]![0]);
        Assert.Equal("text", (string?)host.Requests.First().Body!["input"]![0]);
        Assert.Equal(2, (int?)host.Requests.First().Body!["trace"]!["value"]![0]);

        using var native = await host.PostAsync(Embed, """
            {"model":"libertai/vendor/Embedding","input":"text","libertai":{"trace":{"value":[3,null]}}}
            """, Key("libertai"));
        var body = await Body(native);
        Assert.Equal(0.25, (double?)body["data"]![0]!["embedding"]![0]);
        Assert.Equal(1, (int?)body["trace"]!["stages"]![0]);
        Assert.All(host.Requests, request => AssertCredentials(request, "libertai"));
    }

    [Fact]
    public async Task LibertAI_inlines_images_and_preserves_metadata_in_images_and_chat()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/images", """
            {"model":"libertai/vendor/Draw","prompt":"draw","n":2,"seed":3,"aspectRatio":"16:9",
             "providerOptions":{"libertai":{"n":4,"model":"forged","trace":{"values":[null,true]}}}}
            """, Key("libertai"));
        var result = await Body(sdk);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal("native-1", (string?)result["providerMetadata"]!["libertai"]!["data"]![0]!["image_id"]);
        Assert.Null(result["providerMetadata"]!["libertai"]!["data"]![0]!["b64_json"]);
        Assert.Contains("aspectRatio", result["warnings"]!.ToJsonString());
        Assert.Contains("seed", result["warnings"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal(2, (int?)sent.Body!["n"]);
        Assert.Equal("draw", (string?)sent.Body["prompt"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.True((bool?)sent.Body["trace"]!["values"]![1]);
        Assert.Null(sent.Body["seed"]);
        Assert.Null(sent.Body["aspect_ratio"]);

        using var stream = await host.PostAsync(Image, """{"model":"libertai/vendor/Draw","prompt":"draw","stream":true,"partial_images":1}""", Key("libertai"));
        var events = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", events);
        Assert.Contains("native-1", events);
        Assert.False(host.Requests.Last().Stream);
        Assert.Null(host.Requests.Last().Body!["partial_images"]);

        using var chat = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "libertai/vendor/Draw", true).ToJsonString(), Key("libertai"));
        var chatWire = await GatewayTests.Success(chat);
        Assert.Contains("generate_image", chatWire);
        Assert.Contains("AQID", chatWire);
        Assert.Contains("native-1", chatWire);
        Assert.DoesNotContain(host.Requests, request => request.Path == Chat);
    }

    [Fact]
    public async Task LibertAI_returns_WAV_and_frames_it_for_streaming_and_chat()
    {
        await using var host = await Start(Reply);
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"libertai/vendor/Voice","text":"hello","outputFormat":"wav","instructions":"slowly","language":"en",
             "providerOptions":{"libertai":{"voice":"narrator","speed":1.25,"future":[null,true],"input":"forged"}}}
            """, Key("libertai"));
        var result = await Body(sdk);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("audio/wav", (string?)result["audio"]!["mediaType"]);
        Assert.Contains("speech-1", result["providerMetadata"]!.ToJsonString());
        Assert.Contains("instructions", result["warnings"]!.ToJsonString());
        Assert.Contains("language", result["warnings"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("hello", (string?)sent.Body!["input"]);
        Assert.Equal("narrator", (string?)sent.Body["voice"]);
        Assert.Equal(1.25, (double?)sent.Body["speed"]);
        Assert.True((bool?)sent.Body["future"]![1]);
        Assert.Null(sent.Body["instructions"]);
        Assert.Null(sent.Body["language"]);

        using var binary = await host.PostAsync(Speech, """{"model":"libertai/vendor/Voice","input":"hello"}""", Key("libertai"));
        Assert.Equal("audio/wav", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var stream = await host.PostAsync(Speech, """{"model":"libertai/vendor/Voice","input":"hello","stream_format":"sse"}""", Key("libertai"));
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.Contains("AQID", wire);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);

        var turn = GatewayTests.Request(Vercel, "libertai/vendor/Voice", true);
        turn["providerMetadata"] = JsonNode.Parse("""{"libertai":{"voice":"other","future":[false,null]}}""");
        using var chat = await host.PostAsync(Vercel, turn.ToJsonString(), Key("libertai"));
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Equal("other", (string?)host.Requests.Last().Body!["voice"]);
        Assert.DoesNotContain(host.Requests, request => request.Path == Chat);
    }

    [Theory]
    [InlineData(Image, """{"model":"libertai/vendor/Draw","prompt":"draw","n":5}""")]
    [InlineData("/v1/images/edits", """{"model":"libertai/vendor/Draw","prompt":"edit","images":[{"image_url":"https://media.example.com/input.png"}],"stream":true}""")]
    [InlineData(Speech, """{"model":"libertai/vendor/Voice","input":"hello","response_format":"mp3"}""")]
    [InlineData(Speech, """{"model":"libertai/vendor/Voice","input":"hello","speed":5}""")]
    [InlineData(Embed, """{"model":"lexico/vendor/Model","input":"hello"}""")]
    public async Task Unsupported_operations_and_invalid_options_do_not_call_upstream(string path, string body)
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(path, body, Key("lexico"), Key("libertai"));
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddLexiCo().AddMia21().AddLibertAI(),
            additionalHttpClients: ["lexico", "mia21", "libertai", "libertai-assets"]);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        Models when request.Host == Host("libertai") => FixtureHost.Json("""
            {"data":[{"id":"vendor/Model","owned_by":"vendor"},{"id":"vendor/Draw","type":"image_generation"},
                     {"id":"vendor/Voice","type":"text_to_speech"},{"id":"vendor/Embedding","type":"embeddings"}]}
            """),
        Models => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"}]}"""),
        Image => FixtureHost.Json("""{"data":[{"b64_json":"AQID","image_id":"native-1"}],"trace":{"values":[true,null]}}"""),
        Embed => FixtureHost.Json("""
            {"object":"list","model":"vendor/Embedding","data":[{"object":"embedding","embedding":[0.25,0.5],"index":0}],
             "usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"stages":[1,null]}}
            """),
        Speech => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, Headers = { { "X-Request-Id", "speech-1" } } },
        Chat => FixtureHost.Reply(request),
        _ => throw new InvalidOperationException(request.Path)
    };

    private static string Host(string id) => id switch { "lexico" => "api.lexisaas.com", "mia21" => "api.mia21.com", _ => "api.libertai.io" };
    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static void AssertCredentials(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal(Host(provider), request.Host);
        var key = Key(provider).Value;
        if (provider == "mia21")
        {
            Assert.Equal(key, request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
        }
        else
        {
            Assert.Equal($"Bearer {key}", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("X-API-Key"));
        }
        Assert.All(new[] { "lexico", "mia21", "libertai" }, id => Assert.False(request.Headers.ContainsKey(Key(id).Name)));
    }
}
