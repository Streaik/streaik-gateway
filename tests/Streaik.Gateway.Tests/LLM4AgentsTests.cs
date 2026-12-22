using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class LLM4AgentsTests
{
    private static readonly (string, string) Key = ("X-LLM4Agents-Key", "router-fixture-key");
    private const string NativeChatModel = "vendor/chat";
    private static readonly string Catalog = """
        {"models":[{"slug":"vendor/chat","displayName":"Vendor Chat","provider":"vendor","contextWindow":2000,"inputPricePer1M":2,"outputPricePer1M":4},
        {"slug":"vendor/multi-embed","types":["language","embedding"],"inputPricePer1M":0.5,"outputPricePer1M":0},
        {"slug":"vendor/audio","type":"transcription"},{"slug":"vendor/movie","type":"video"}]}
        """;

    [Fact]
    public async Task Discovery_uses_the_caller_key_and_keeps_model_ids_types_and_prices()
    {
        await using var host = await Start(request => request.Headers["Authorization"] == "Bearer " + Key.Item2
            ? FixtureHost.Json(Catalog) : FixtureHost.Json("""{"models":[{"slug":"other/chat"}]}"""));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("llm4agents/", await GatewayTests.Success(anonymous));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var chat = Assert.Single(models, model => (string?)model?["id"] == "llm4agents/" + NativeChatModel)!;
        Assert.Equal(0.000002m, (decimal?)chat["pricing"]?["input"]);
        Assert.Equal(2000, (int?)chat["context_window"] ?? (int?)chat["contextWindow"]);
        Assert.Equal(2, models.Count(model => (string?)model?["id"] == "llm4agents/vendor/multi-embed"));
        Assert.Contains(models, model => (string?)model?["id"] == "llm4agents/vendor/audio" && (string?)model?["type"] == "transcription");
        Assert.Contains(models, model => (string?)model?["id"] == "llm4agents/x-ai/grok-voice-tts-1.0" && (string?)model?["type"] == "speech");
        Assert.DoesNotContain(models, model => (string?)model?["id"] == "llm4agents/vendor/movie");
        using var other = await host.GetAsync("/v1/models", (Key.Item1, "different-router-key"));
        var otherModels = await GatewayTests.Success(other);
        Assert.Contains("llm4agents/other/chat", otherModels);
        Assert.DoesNotContain("llm4agents/vendor/chat", otherModels);
        Assert.All(host.Requests, request => Assert.Equal("/api/v1/models", request.Path));
    }

    [Fact]
    public async Task OpenAI_chat_and_media_routes_forward_native_slugs_and_preserve_usage()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/models" => FixtureHost.Json(Catalog),
            "/v1/chat/completions" when request.Stream => FixtureHost.Sse("""
                {"id":"chat_fixture","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[{"index":0,"delta":{"content":"streamed text"},"finish_reason":"stop"}]}
                """, """
                {"id":"chat_fixture","object":"chat.completion.chunk","created":1,"model":"vendor/chat","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}
                """, "[DONE]"),
            "/v1/chat/completions" => FixtureHost.Json("""
                {"id":"chat_fixture","object":"chat.completion","created":1,"model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}
                """),
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"vendor/multi-embed","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"audio transcript"}"""),
            "/v1/audio/speech" => Charge(new() { Content = new StringContent("fixture-audio", Encoding.UTF8, "audio/mpeg") }, "2"),
            "/v1/images/generations" => Charge(FixtureHost.Json("""
                {"created":4,"data":[{"b64_json":"YWJj","media_type":"image/png"}],"usage":{"cost":0.07}}
                """), "9"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"llm4agents/vendor/chat","messages":[{"role":"user","content":"Hi"}]}
            """, Key);
        var completion = JsonNode.Parse(await GatewayTests.Success(chat))!;
        Assert.Equal(11, (int?)completion["usage"]?["total_tokens"]);
        Assert.Equal(0.000028m, (decimal?)completion["metadata"]?["gateway"]?["cost"]);
        using var streamed = await host.PostAsync("/v1/chat/completions", """
            {"model":"llm4agents/vendor/chat","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"Hi"}]}
            """, Key);
        Assert.Contains("streamed text", await GatewayTests.Success(streamed));

        using var embedding = await host.PostAsync("/api/embeddings", """{"model":"llm4agents/vendor/multi-embed","values":["hi"]}""", Key);
        var vectors = JsonNode.Parse(await GatewayTests.Success(embedding))!;
        Assert.Equal(0.000001m, (decimal?)vectors["providerMetadata"]?["gateway"]?["cost"]);

        using var form = new MultipartFormDataContent { { new StringContent("llm4agents/vendor/audio"), "model" },
            { new ByteArrayContent([1, 2, 3]), "file", "clip.wav" } };
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Key);
        Assert.Contains("audio transcript", await GatewayTests.Success(transcript));
        Assert.Contains("vendor/audio", Assert.Single(host.Requests, request => request.Path == "/v1/audio/transcriptions").RawBody);

        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"llm4agents/x-ai/grok-voice-tts-1.0","input":"Hello","voice":"eve"}
            """, Key);
        Assert.Equal("fixture-audio", await GatewayTests.Success(speech));
        using var image = await host.PostAsync("/api/chat", """
            {"model":"llm4agents/x-ai/grok-imagine-image-quality","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"A tree"}]}]}
            """, Key);
        var imageReply = await GatewayTests.Success(image);
        Assert.Contains("YWJj", imageReply);
        Assert.Contains("0.09", imageReply);
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + Key.Item2, request.Headers["Authorization"]));
        Assert.All(host.Requests.Where(request => request.Path == "/v1/chat/completions"), request => Assert.Equal(NativeChatModel, (string?)request.Body?["model"]));
    }

    private static HttpResponseMessage Charge(HttpResponseMessage response, string cents)
    {
        response.Headers.Add("X-Charged-Usd-Cents", cents);
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddLLM4Agents(), additionalHttpClients: ["llm4agents", "llm4agents-assets"]);
}
