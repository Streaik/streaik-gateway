using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class FoureverlandGetGoAPIFreedomGPTTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Four = "foureverland", GetGo = "getgoapi", Freedom = "freedomgpt";
    private const string FourHost = "ai.api.4everland.org", GetGoHost = "api.getgoapi.com", FreedomHost = "chat.freedomgpt.com";
    private const string Native = """{"levels":[null,0,false,{"future":[]}]}""";

    [Fact]
    public async Task Model_discovery_keeps_native_ids_pricing_and_media_types()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (FourHost, "/api/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","context_length":32768,"name":"Vendor model","description":"4EVERLAND catalog","pricing":{"prompt":"0.000002","completion":0.000004}}]}"""),
            (GetGoHost, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"catalog-vendor"}]}"""),
            _ => Catalog(request)
        });

        using var response = await host.GetAsync("/v1/models", Key(Four), Key(GetGo), Key(Freedom));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => row!["id"]!.GetValue<string>());
        var four = models[$"{Four}/vendor/Model"]!;
        Assert.Equal("language", (string?)four["type"]);
        Assert.Equal(32768, (int?)four["context_window"]);
        Assert.Equal("Vendor model", (string?)four["name"]);
        Assert.Equal("4EVERLAND catalog", (string?)four["description"]);
        Assert.Equal(0.000002m, (decimal?)four["pricing"]!["input"]);
        Assert.Equal(0.000004m, (decimal?)four["pricing"]!["output"]);
        Assert.Equal("catalog-vendor", (string?)models[$"{GetGo}/vendor/Model"]!["owned_by"]);
        Assert.Equal("language", (string?)models[$"{Freedom}/vendor/Model"]!["type"]);
        Assert.Equal("image", (string?)models[$"{Freedom}/opaque-image-id"]!["type"]);
        foreach (var model in new[] { "actor-gpt", "actor-gpt/anna", "actor-gpt/anna/studio-voice" })
            Assert.Equal("video", (string?)models[$"{Freedom}/{model}"]!["type"]);
        Assert.Equal("Bearer fixture-foureverland", host.Requests.Single(r => r.Host == FourHost).Headers["Authorization"]);
        Assert.Equal("Bearer fixture-getgoapi", host.Requests.Single(r => r.Host == GetGoHost).Headers["Authorization"]);
        Assert.All(host.Requests.Where(r => r.Host == FreedomHost), r => Assert.DoesNotContain("Authorization", r.Headers.Keys));
    }

    public static IEnumerable<object[]> ChatRoutes =>
        from provider in new[] { Four, GetGo, Freedom }
        from route in new[] { Chat, Responses, Messages, Vercel }
        from stream in route == Vercel ? new[] { true } : new[] { false, true }
        select new object[] { provider, route, stream };

    [Theory]
    [MemberData(nameof(ChatRoutes))]
    public async Task Chat_routes_use_native_transport_and_round_trip_unknown_JSON(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Method == "GET" ? Catalog(request) : stream
            ? FixtureHost.Sse("""
                {"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"role":"assistant","content":"provider reply"},"finish_reason":null}],"future_response":{"values":[null,0,false]}}
                """, """
                {"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}}
                """, "[DONE]")
            : FixtureHost.Json("""
                {"id":"chatcmpl-fixture","object":"chat.completion","created":1,"model":"vendor/Model","choices":[{"index":0,"message":{"role":"assistant","content":"provider reply"},"finish_reason":"stop"}],"future_response":{"values":[null,0,false]},"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}}
                """));
        var request = Turn(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"future_request":{{Native}},"model":"wrong","stream":{{(!stream).ToString().ToLowerInvariant()}},"Authorization":"wrong","messages":[]}""")!;
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;

        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("provider reply", wire);
        Assert.Contains("future_response", wire);
        if (stream) Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var call = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(provider switch { Four => FourHost, GetGo => GetGoHost, _ => FreedomHost }, call.Host);
        Assert.Equal(provider == GetGo ? Chat : "/api" + Chat, call.Path);
        Assert.Equal($"Bearer fixture-{provider}", call.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)call.Body!["model"]);
        Assert.Equal(stream, (bool?)call.Body["stream"]);
        Assert.NotEmpty(call.Body["messages"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), call.Body["future_request"]));
        Assert.Null(call.Body[provider]);
        Assert.DoesNotContain("wrong", call.RawBody);
    }

    [Fact]
    public async Task Private_chat_and_catalog_do_not_make_unauthenticated_calls()
    {
        await using var host = await Start(request => throw new InvalidOperationException($"Unexpected {request.Host} request."));
        using var models = await host.GetAsync("/v1/models");
        var catalog = await GatewayTests.Success(models);
        Assert.DoesNotContain(Four + "/", catalog);
        Assert.DoesNotContain(GetGo + "/", catalog);
        foreach (var provider in new[] { Four, GetGo, Freedom })
        {
            using var response = await host.PostAsync(Chat, Turn(Chat, provider + "/vendor/Model", false).ToJsonString());
            Assert.False(response.IsSuccessStatusCode);
        }
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("/v1/images/generations", false)]
    [InlineData("/v1/images/generations", true)]
    [InlineData("/api/images", false)]
    [InlineData(Vercel, true)]
    public async Task FreedomGPT_image_routes_download_inline_and_keep_native_metadata(string route, bool stream)
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (FreedomHost, "/api/v1/images/generations") => FixtureHost.Json("""
                {"created":"2026-01-02T00:00:00Z","data":[{"url":"https://assets.example/drawing.webp?signature=private","details":{"values":[false,null]}}],"trace":{"billable":0},"apiKey":"echoed-secret"}
                """),
            ("assets.example", "/drawing.webp?signature=private") => Asset("image/webp"),
            _ => Catalog(request)
        });
        var options = JsonNode.Parse($$"""{"future_request":{{Native}},"model":"wrong","prompt":"wrong","authorization":"wrong"}""")!;
        JsonObject request;
        if (route == Vercel)
        {
            request = Turn(route, $"{Freedom}/opaque-image-id", true);
            request["providerMetadata"] = new JsonObject { [Freedom] = options };
        }
        else
        {
            request = new() { ["model"] = $"{Freedom}/opaque-image-id", ["prompt"] = "a fixture prompt", ["n"] = 1 };
            request["providerOptions"] = new JsonObject { [Freedom] = options };
            if (stream) request["stream"] = true;
        }
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(Freedom));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("billable", wire);
        Assert.Contains("details", wire);
        Assert.DoesNotContain("signature=private", wire);
        Assert.DoesNotContain("echoed-secret", wire);
        if (stream && route != Vercel) Assert.Contains("image_generation.completed", wire);
        if (route == Vercel)
        {
            Assert.Contains("\"type\":\"file\"", wire);
            Assert.Contains("data:image/webp;base64,AQID", wire);
        }
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("Bearer fixture-freedomgpt", submit.Headers["Authorization"]);
        Assert.Equal("opaque-image-id", (string?)submit.Body!["model"]);
        Assert.Equal("a fixture prompt", (string?)submit.Body["prompt"]);
        if (route != Vercel) Assert.Equal(1, (int?)submit.Body["numberOfImages"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), submit.Body["future_request"]));
        Assert.DoesNotContain("wrong", submit.RawBody);
        Assert.DoesNotContain("Authorization", host.Requests.Single(r => r.Host == "assets.example").Headers.Keys);
    }

    [Fact]
    public async Task ActorGPT_status_is_stateless_and_bound_to_credentials()
    {
        string path;
        await using (var first = await Start(request => request.Method == "GET" ? Catalog(request) : FixtureHost.Json("""
            {"videoId":"vid?42&mode=1","trace":{"queue":[false,null]}}
            """)))
        {
            using var response = await first.PostAsync("/api/videos", """
                {"model":"freedomgpt/actor-gpt/anna/studio-voice","prompt":"fixture script","duration":4,
                 "providerOptions":{"freedomgpt":{"actorId":"wrong","voiceId":"wrong","script":"wrong","videoId":"wrong","future_request":{"levels":[null,0,false,{"future":[]}]}}}}
                """, Key(Freedom));
            var result = await Body(response);
            path = "/api/videos/" + (string?)result["operation"];
            Assert.Equal("[false,null]", result["providerMetadata"]![Freedom]!["trace"]!["queue"]!.ToJsonString());
            Assert.Equal("duration", (string?)result["warnings"]![0]!["feature"]);
            var submit = Assert.Single(first.Requests, r => r.Method == "POST");
            Assert.Equal("/api/v1/actor-gpt/create", submit.Path);
            Assert.Equal("actor-original", (string?)submit.Body!["actorId"]);
            Assert.Equal("voice-original", (string?)submit.Body["voiceId"]);
            Assert.Equal("fixture script", (string?)submit.Body["script"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), submit.Body["future_request"]));
            Assert.DoesNotContain("wrong", submit.RawBody);
        }

        var polls = 0;
        await using var second = await Start(request => (request.Host, request.Path) switch
        {
            (FreedomHost, "/api/v1/actor-gpt/get?videoId=vid%3F42%26mode%3D1") => Interlocked.Increment(ref polls) == 1
                ? FixtureHost.Json("""{"videoUrl":null,"progress":{"percent":20}}""")
                : FixtureHost.Json("""{"videoUrl":"https://assets.example/actor.mp4?signature=private","extra":[false,0],"accessToken":"echoed-secret"}"""),
            ("assets.example", "/actor.mp4?signature=private") => Asset("video/mp4"),
            _ => throw new InvalidOperationException($"Unexpected upstream path: {request.Path}")
        });
        using var denied = await second.GetAsync(path, (Key(Freedom).Item1, "wrong-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Empty(second.Requests);
        using var pending = await second.GetAsync(path, Key(Freedom));
        var progress = await Body(pending);
        Assert.Equal("pending", (string?)progress["status"]);
        Assert.Equal(20, (int?)progress["providerMetadata"]![Freedom]!["progress"]!["percent"]);
        using var completed = await second.GetAsync(path, Key(Freedom));
        var output = await Body(completed);
        Assert.Equal("completed", (string?)output["status"]);
        Assert.Equal("AQID", (string?)output["videos"]![0]!["data"]);
        Assert.Equal("[false,0]", output["providerMetadata"]![Freedom]!["extra"]!.ToJsonString());
        Assert.DoesNotContain("signature=private", output.ToJsonString());
        Assert.DoesNotContain("echoed-secret", output.ToJsonString());
        Assert.All(second.Requests.Where(r => r.Host == FreedomHost), r => Assert.Equal("Bearer fixture-freedomgpt", r.Headers["Authorization"]));
        Assert.DoesNotContain("Authorization", second.Requests.Single(r => r.Host == "assets.example").Headers.Keys);
    }

    [Fact]
    public async Task ActorGPT_generic_model_uses_provider_options_on_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/actor-gpt/create" => FixtureHost.Json("""{"videoId":"video","queued":true}"""),
            "/api/v1/actor-gpt/get?videoId=video" => FixtureHost.Json("""{"videoUrl":"https://assets.example/actor.mp4","metadata":[null,false]}"""),
            "/actor.mp4" => Asset("video/mp4"),
            _ => throw new InvalidOperationException($"Unexpected upstream path: {request.Path}")
        });
        var input = Turn(Vercel, $"{Freedom}/actor-gpt", true);
        input["providerMetadata"] = JsonNode.Parse("""{"freedomgpt":{"actorId":"custom-actor","voiceId":"custom-voice"}}""");
        using var response = await host.PostAsync(Vercel, input.ToJsonString(), Key(Freedom));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("metadata", wire);
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("custom-actor", (string?)submit.Body!["actorId"]);
        Assert.Equal("custom-voice", (string?)submit.Body["voiceId"]);
    }

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var request = new JsonObject { ["model"] = model, ["stream"] = stream };
        if (route == Responses) request["input"] = "a fixture prompt";
        else request["messages"] = JsonNode.Parse(route == Vercel
            ? """[{"id":"user-1","role":"user","parts":[{"type":"text","text":"a fixture prompt"}]}]"""
            : """[{"role":"user","content":"a fixture prompt"}]""");
        if (route == Messages) request["max_tokens"] = 30;
        return request;
    }

    private static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        (FreedomHost, "/api/v1/models") => FixtureHost.Json("""[{"model":"vendor/Model","type":"text"},{"model":"opaque-image-id","type":"image"}]"""),
        (FreedomHost, "/api/v1/actor-gpt/actors") => FixtureHost.Json("""[{"actorId":"actor-original","name":"Ánna"}]"""),
        (FreedomHost, "/api/v1/actor-gpt/voices") => FixtureHost.Json("""[{"voiceId":"voice-original","name":"Studio Voice"}]"""),
        _ => throw new InvalidOperationException($"Unexpected upstream path: {request.Host}{request.Path}")
    };

    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }
    };

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddFoureverland().AddGetGoAPI().AddFreedomGPT(),
            additionalHttpClients: [Four, GetGo, Freedom, "freedomgpt-assets"]);
}
