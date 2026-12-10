using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Tinfoil;
using Streaik.Providers.Waslo;
using Streaik.Providers.WaveSpeed;
using Streaik.Vercel.Models;

namespace Streaik.Gateway.Tests;

public sealed class TinfoilWaveSpeedWasloTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelDiscoveryPreservesNativeIdsAndOnlySupportedPricing(bool bare)
    {
        const string wave = """
            [{"id":"vendor/text","context_window":64000,"max_tokens":2048,"pricing":{"unit":"per_1m_tokens","input":2,"output_per_1m_tokens":4,"input_cache_read":0.5}},
             {"id":"non-usd","pricing":{"currency":"EUR","input_per_1m_tokens":2,"output_per_1m_tokens":5}}]
            """;
        await using var host = await StartAsync(request => request.Host switch
        {
            "inference.tinfoil.sh" => FixtureHost.Json("""{"data":[{"id":"speech","type":"tts"},{"id":"secret-chat","type":"chat","created":2},{"id":"secret-chat","type":"code"},{"id":"safety","type":"safety","created":1}]}"""),
            "llm.wavespeed.ai" => FixtureHost.Json(bare ? wave : "{\"data\":" + wave + "}"),
            _ => FixtureHost.Json("""{"data":[]}""")
        });
        using var response = await host.GetAsync("/v1/models");
        var json = await ReadAsync(response);
        var models = json["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!, model => model!);
        Assert.Contains("tinfoil/secret-chat", models.Keys);
        Assert.Contains("tinfoil/safety", models.Keys);
        Assert.DoesNotContain("tinfoil/speech", models.Keys);
        Assert.Contains("waslo/reply", models.Keys);
        var model = models["wavespeed/vendor/text"];
        Assert.Equal(64000, (int)model["context_window"]!);
        Assert.Equal(0.000002m, decimal.Parse(model["pricing"]!["input"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(models["wavespeed/non-usd"]["pricing"]);
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests, r => r.Host == "inference.tinfoil.sh").Headers);
        Assert.Equal("Bearer wave-key", Assert.Single(host.Requests, r => r.Host == "llm.wavespeed.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("tinfoil", "/v1/chat/completions", false)]
    [InlineData("tinfoil", "/v1/responses", false)]
    [InlineData("tinfoil", "/v1/messages", true)]
    [InlineData("tinfoil", "/api/chat", true)]
    [InlineData("wavespeed", "/v1/chat/completions", true)]
    [InlineData("wavespeed", "/api/chat", true)]
    public async Task ChatTransportPreservesRawOptionsAndResultMetadata(string provider, string endpoint, bool stream)
    {
        await using var host = await StartAsync(upstream => upstream.Stream ? FixtureHost.Sse(
            """{"id":"chatcmpl_a","model":"vendor/text","choices":[{"index":0,"delta":{"role":"assistant","content":"hello","vendor_delta":{"n":1}},"finish_reason":null}]}""",
            """{"id":"chatcmpl_a","model":"vendor/text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"vendor_result":{"id":91}}""", "[DONE]")
            : FixtureHost.Json("""{"id":"chatcmpl_a","object":"chat.completion","created":1,"model":"vendor/text","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"vendor_result":{"id":91}}"""));
        var wire = endpoint switch
        {
            "/v1/responses" => $$"""{"model":"{{provider}}/vendor/text","input":"hi","{{provider}}":{"extra":{"n":12},"model":"wrong","stream":true} }""",
            "/api/chat" => $$"""{"id":"c","model":"{{provider}}/vendor/text","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"hi"}]}],"providerMetadata":{"{{provider}}":{"extra":{"n":12},"model":"wrong","stream":false} } }""",
            _ => $$"""{"model":"{{provider}}/vendor/text","max_tokens":20,"stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"hi"}],"{{provider}}":{"extra":{"n":12},"model":"wrong","stream":false} }"""
        };
        using var response = await host.PostAsync(endpoint, wire);
        var text = await ReadTextAsync(response);
        Assert.Contains("hello", text);
        Assert.Contains("vendor_result", text);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider == "tinfoil" ? "inference.tinfoil.sh" : "llm.wavespeed.ai", sent.Host);
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.Equal("vendor/text", (string?)sent.Body!["model"]);
        Assert.Equal(12, (int)sent.Body["extra"]!["n"]!);
        Assert.False(sent.Body.AsObject().ContainsKey(provider));
        Assert.Equal(stream, sent.Stream);
    }

    [Theory]
    [InlineData("responses", false)]
    [InlineData("responses", true)]
    [InlineData("messages", false)]
    [InlineData("messages", true)]
    public async Task WaveSpeedUsesNativeTextEndpoints(string protocol, bool stream)
    {
        const string response = """{"id":"resp_test","object":"response","status":"completed","model":"native","created_at":1,"output":[],"native_field":{"job":3}}""";
        const string message = """{"id":"msg_test","type":"message","role":"assistant","model":"native","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1},"native_field":{"job":3}}""";
        await using var host = await StartAsync(sent => protocol == "responses"
            ? (sent.Stream ? FixtureHost.Sse("{\"type\":\"response.completed\",\"sequence_number\":0,\"response\":" + response + "}") : FixtureHost.Json(response))
            : (sent.Stream ? FixtureHost.Sse("{\"type\":\"message_start\",\"message\":" + message + "}", """{"type":"message_stop"}""") : FixtureHost.Json(message)));
        const string native = "\"wavespeed\":{\"native_control\":[1,2],\"model\":\"wrong\"}";
        var input = protocol == "responses" ? "\"input\":\"hello\"" : "\"max_tokens\":10,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]";
        using var result = await host.PostAsync($"/v1/{protocol}", $$"""{"model":"wavespeed/native","stream":{{(stream ? "true" : "false")}},{{input}},{{native}}}""",
            protocol == "messages" && stream ? [("anthropic-version", "2025-01-01"), ("anthropic-beta", "fake-beta")] : []);
        Assert.Contains("native_field", await ReadTextAsync(result));
        var sent = Assert.Single(host.Requests);
        Assert.Equal($"/v1/{protocol}", sent.Path);
        Assert.Equal("Bearer wave-key", sent.Headers["Authorization"]);
        Assert.Equal("native", (string?)sent.Body!["model"]);
        Assert.Equal(2, (int)sent.Body!["native_control"]![1]!);
        if (protocol == "messages") Assert.Equal(stream ? "2025-01-01" : "2023-06-01", sent.Headers["anthropic-version"]);
        if (protocol == "messages" && stream) Assert.Equal("fake-beta", sent.Headers["anthropic-beta"]);
    }

    [Theory]
    [InlineData("chat/completions", false)]
    [InlineData("chat/completions", true)]
    [InlineData("responses", false)]
    [InlineData("responses", true)]
    [InlineData("messages", false)]
    [InlineData("messages", true)]
    public async Task WasloMakesOneReplyPerTurnAndProjectsMediaAndMetadata(string protocol, bool stream)
    {
        await using var host = await StartAsync(WasloAssets);
        var input = protocol == "responses" ? "\"input\":\"latest\",\"instructions\":\"native system\"" : "\"max_tokens\":50,\"messages\":[{\"role\":\"user\",\"content\":\"old\"},{\"role\":\"assistant\",\"content\":\"old answer\"},{\"role\":\"user\",\"content\":\"latest\"}]";
        using var response = await host.PostAsync($"/v1/{protocol}", $$"""
            {"model":"waslo/reply","stream":{{(stream ? "true" : "false")}},{{input}},"waslo":{"userId":"stable","message":"ignored",
                "systemPrompt":"native system","responseFormat":"voice","tools":["catalog"],"future":{"enabled":true},
                "media":[{"type":"pdf","mimeType":"application/pdf","base64":"YWJj"}]} }
            """, ("Idempotency-Key", "same-turn"));
        var text = await ReadTextAsync(response);
        Assert.Contains("native reply", text);
        Assert.Contains("classification", text);
        Assert.Contains("YWJj", text); // downloaded voice bytes, not the signed URL
        Assert.DoesNotContain("provider-secret", text);
        if (protocol != "chat/completions") Assert.Contains("image/png", text);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("/v1/agent/reply", sent.Path);
        Assert.Equal("Bearer waslo-key", sent.Headers["Authorization"]);
        Assert.Equal("same-turn", sent.Headers["Idempotency-Key"]);
        Assert.Equal("latest", (string?)sent.Body!["message"]);
        Assert.Equal("stable", (string?)sent.Body["userId"]);
        Assert.Equal("native system", (string?)sent.Body["systemPrompt"]);
        Assert.True((bool)sent.Body["future"]!["enabled"]!);
        Assert.Equal("pdf", (string?)sent.Body["media"]![0]!["type"]);
        Assert.False(sent.Body.AsObject().ContainsKey("stream"));
        Assert.All(host.Requests.Where(request => request.Method == "GET"), asset =>
        {
            Assert.DoesNotContain("Authorization", asset.Headers);
            Assert.DoesNotContain("Idempotency-Key", asset.Headers);
        });
    }

    [Fact]
    public async Task VercelWasloUsesTrustedIdentityAndInlineFilesWithoutSendingHistory()
    {
        await using var host = await StartAsync(WasloAssets, services => services.AddSingleton<IWasloEndUserIdResolver, TrustedWasloUser>());
        using var response = await host.PostAsync("/api/chat", """
            {"id":"not-a-user","model":"waslo/reply","messages":[{"role":"system","id":"sys","parts":[{"type":"text","text":"native instructions"}]},
              {"role":"user","id":"latest","parts":[{"type":"text","text":"latest"},{"type":"file","mediaType":"video/mp4","url":"data:video/mp4;base64,YWJj"}]}],
              "providerMetadata":{"waslo":{"userId":"client-value","responseFormat":"voice","classify":true}}}
            """);
        var stream = await ReadTextAsync(response);
        Assert.Contains("data:image/png;base64,YWJj", stream);
        Assert.Contains("data:audio/mpeg;base64,YWJj", stream);
        Assert.Contains("classification", stream);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("trusted-test-user", (string?)sent.Body!["userId"]);
        Assert.Equal("native instructions", (string?)sent.Body["systemPrompt"]);
        Assert.Equal("video", (string?)sent.Body["media"]![0]!["type"]);
        Assert.DoesNotContain("not-a-user", sent.Body.ToJsonString());
    }

    [Fact]
    public async Task WasloRejectsMissingIdentityAndBadMediaBeforeCallingUpstream()
    {
        await using var host = await StartAsync(WasloAssets);
        using var missing = await host.PostAsync("/api/chat", """
            {"id":"conversation-not-user","model":"waslo/reply","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"latest"}]}]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var bad = await host.PostAsync("/v1/responses", """
            {"model":"waslo/reply","input":"latest","waslo":{"userId":"stable","media":[{"type":"image","mimeType":"image/png","base64":"not base64"}]}}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task WasloDoesNotRetryStatefulRepliesWhenAnAssetIsInvalidOrUnavailable()
    {
        await using var host = await StartAsync(sent => sent.Method == "POST"
            ? FixtureHost.Json("""{"reply":"native reply","audioUrl":"https://127.0.0.1/voice.mp3","products":[{"imageUrl":"https://cdn.example.com/404"}]}""")
            : FixtureHost.Json("{}", HttpStatusCode.NotFound));
        using var response = await host.PostAsync("/v1/responses", """{"model":"waslo/reply","input":"latest","waslo":{"userId":"stable"}}""");
        Assert.Contains("gateway_omitted_assets", await ReadTextAsync(response));
        Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("cdn.example.com", Assert.Single(host.Requests, request => request.Method == "GET").Host);
    }

    private static async Task<FixtureHost> StartAsync(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, Action<IServiceCollection>? configure = null)
    {
        var host = await FixtureHost.StartAsync(reply, services =>
        {
            services.AddTinfoil().AddWaveSpeed().AddWaslo();
            configure?.Invoke(services);
        }, additionalHttpClients: ["tinfoil", "wavespeed", "waslo", "waslo-assets"]);
        host.Client.DefaultRequestHeaders.Add("x-tinfoil-key", "tinfoil-key");
        host.Client.DefaultRequestHeaders.Add("x-wavespeed-key", "wave-key");
        host.Client.DefaultRequestHeaders.Add("x-waslo-key", "waslo-key");
        return host;
    }

    private static HttpResponseMessage WasloAssets(FixtureHost.UpstreamRequest sent)
    {
        if (sent.Method == "POST") return FixtureHost.Json("""
            {"reply":"native reply","request_id":"waslo-42","classification":{"intent":"booking"},"audioUrl":"https://cdn.example.com/voice?token=provider-secret",
             "products":[{"title":"item","imageUrl":"https://cdn.example.com/image"}]}
            """);
        var content = new ByteArrayContent("abc"u8.ToArray());
        content.Headers.ContentType = new(sent.Path.StartsWith("/voice", StringComparison.Ordinal) ? "audio/mpeg" : "image/png");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static async Task<string> ReadTextAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return text;
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) => JsonNode.Parse(await ReadTextAsync(response))!;

    private sealed class TrustedWasloUser : IWasloEndUserIdResolver
    {
        public string Resolve(ChatRequest request, ClaimsPrincipal principal) => "trusted-test-user";
    }
}
