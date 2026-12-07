using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AgentAIGatewayClankieCallMissedTests
{
    [Fact]
    public async Task CatalogsUsePublicAuthenticatedAndStaticDiscovery()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.agentaigateway.com", "/v1/models") => PublicCatalog(request),
            ("api.callmissed.com", "/v1/models") => CallMissedCatalog(request),
            _ => FixtureHost.Reply(request)
        });

        using var response = await host.GetAsync("/v1/models", Key("clankie"), Key("callmissed"));
        var models = JsonNode.Parse(await Body(response))!["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(models, model => model!["id"]!.GetValue<string>() == id)!;
        Assert.Equal(64000, Model("agentaigateway/vendor/model")["context_window"]!.GetValue<int>());
        Assert.Equal("language", Model("clankie/gpt-5.2")["type"]!.GetValue<string>());
        var speech = Model("callmissed/vendor/tts-1");
        Assert.Equal("speech", speech["type"]!.GetValue<string>());
        Assert.Equal(8192, speech["context_window"]!.GetValue<int>());
        Assert.NotNull(speech["pricing"]!["input_cache_read"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.clankie.ai");

        static HttpResponseMessage PublicCatalog(FixtureHost.UpstreamRequest request)
        {
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""{"data":[{"id":"vendor/model","context_window":64000,"max_tokens":4000}]}""");
        }

        static HttpResponseMessage CallMissedCatalog(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Bearer fixture-callmissed", request.Headers["Authorization"]);
            return FixtureHost.Json("""[{"id":"vendor/tts-1","context_length":"8192","pricing":{"prompt":"0.01","completion":0.02,"input_cache_read":"0.003"}}]""");
        }
    }

    [Theory]
    [InlineData("agentaigateway", "/v1/chat/completions", "/v1/chat/completions")]
    [InlineData("agentaigateway", "/v1/messages", "/v1/chat/completions")]
    [InlineData("agentaigateway", "/v1/responses", "/v1/chat/completions")]
    [InlineData("clankie", "/v1/responses", "/api/v1/responses")]
    [InlineData("clankie", "/v1/chat/completions", "/api/v1/responses")]
    [InlineData("clankie", "/v1/messages", "/api/v1/responses")]
    [InlineData("callmissed", "/v1/chat/completions", "/v1/chat/completions")]
    [InlineData("callmissed", "/v1/responses", "/v1/chat/completions")]
    [InlineData("callmissed", "/v1/messages", "/v1/messages")]
    public async Task TextProtocolsUseTheSourceBackendInBothModes(string id, string route, string upstream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(upstream, request.Path);
            Assert.Equal($"Bearer fixture-{id}", request.Headers["Authorization"]);
            Assert.Equal("vendor/model", request.Body!["model"]!.GetValue<string>());
            Assert.True(request.Body["native_trace"]!["steps"]![0]!.GetValue<bool>());
            Assert.Null(request.Body[id]);
            if (upstream == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request with { Path = upstream.StartsWith("/api/") ? upstream[4..] : upstream });
        });
        const string messages = "\"messages\":[{\"role\":\"user\",\"content\":\"test\"}]";
        var input = route == "/v1/responses" ? "\"input\":\"test\"" : route == "/v1/messages" ? messages + ",\"max_tokens\":16" : messages;
        foreach (var stream in new[] { "false", "true" })
        {
            using var response = await host.PostAsync(route, $$$"""
                {"model":"{{{id}}}/vendor/model",{{{input}}},"stream":{{{stream}}},
                 "{{{id}}}":{"model":"not-the-routed-model","native_trace":{"steps":[true]}} }
                """, Key(id));
            var body = await Body(response);
            Assert.Contains("hello", body);
            if (upstream == route || id == "clankie")
                Assert.Contains(upstream == "/v1/messages" && stream == "true" ? "future_content" : "future_response", body);
        }
    }

    [Theory]
    [InlineData("agentaigateway", "/v1/chat/completions")]
    [InlineData("clankie", "/api/v1/responses")]
    [InlineData("callmissed", "/v1/chat/completions")]
    public async Task VercelPreservesNativeOptionsAndResponseExtensions(string id, string upstream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(upstream, request.Path);
            Assert.Equal("native", request.Body!["tracking"]!["name"]!.GetValue<string>());
            return FixtureHost.Reply(request with { Path = upstream.StartsWith("/api/") ? upstream[4..] : upstream });
        });
        using var response = await host.PostAsync("/api/chat", $$$"""
            {"model":"{{{id}}}/vendor/model","messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"test"}]}],
             "providerMetadata":{"{{{id}}}":{"tracking":{"name":"native"}} } }
            """, Key(id));
        var body = await Body(response);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
    }

    [Fact]
    public async Task CallMissedEmbeddingsKeepTheNativeResponse()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("embed-model", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("domain", request.Body["task_type"]!.GetValue<string>());
            return FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.2,0.3]}],"usage":{"prompt_tokens":3,"total_tokens":3},"diagnostics":{"trace":"vendor trace"}}""");
        });
        using var response = await host.PostAsync("/api/embeddings", """
            {"model":"callmissed/embed-model","values":["test"],"providerOptions":{"callmissed":{"task_type":"domain"}}}
            """, Key("callmissed"));
        var body = JsonNode.Parse(await Body(response))!;
        Assert.Equal(0.2, body["embeddings"]![0]![0]!.GetValue<double>());
        Assert.Equal("vendor trace", body["response"]!["body"]!["diagnostics"]!["trace"]!.GetValue<string>());
    }

    [Fact]
    public async Task CallMissedFramesEveryImageAndKeepsDiagnosticsWithoutForwardingCredentials()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/output.png?signature=private")
            {
                Assert.Equal("assets.example.com", request.Host);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Bytes([1, 2, 3], "image/png");
            }
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.Null(request.Body!["stream"]);
            Assert.Equal("portrait", request.Body["style_hint"]!.GetValue<string>());
            return FixtureHost.Json("""
                {"data":[{"url":"https://assets.example.com/output.png?signature=private","debug":{"seed":8}},
                {"b64_json":"BAUG","debug":{"seed":13}}],"trace":{"id":"native-image-trace"}}
                """);
        });
        const string request = """
            {"model":"callmissed/image-model","prompt":"tree","n":2,"stream":true,"callmissed":{"style_hint":"portrait"}}
            """;
        using var response = await host.PostAsync("/v1/images/generations", request, Key("callmissed"));
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var body = await Body(response);
        Assert.Equal(2, body.Split("event: image_generation.completed").Length - 1);
        Assert.Contains("AQID", body);
        Assert.Contains("BAUG", body);
        Assert.Contains("native-image-trace", body);
        Assert.DoesNotContain("signature=private", body);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"callmissed/image-model","prompt":"tree","images":[{"image_url":"https://assets.example.com/output.png"}]}
            """, Key("callmissed"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
    }

    [Fact]
    public async Task CallMissedMapsBufferedAudioAndLiveKitTokensWithoutChangingTheContracts()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => Speak(request),
            "/v1/audio/transcriptions" => Transcribe(request),
            "/v1/voice/sessions" => Token(request),
            _ => FixtureHost.Reply(request)
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"callmissed/tts-model","text":"test voice","providerOptions":{"callmissed":{"speaker_style":"soft"}}}
            """, Key("callmissed"));
        Assert.Equal("AQID", JsonNode.Parse(await Body(speech))!["audio"]!["base64"]!.GetValue<string>());

        using var transcription = await host.PostAsync("/api/transcriptions", """
            {"model":"callmissed/stt-model","audio":"AQID","mediaType":"audio/wav","providerOptions":{"callmissed":{"diarize":true}}}
            """, Key("callmissed"));
        var transcript = JsonNode.Parse(await Body(transcription))!;
        Assert.Equal("hello", transcript["text"]!.GetValue<string>());
        Assert.Equal(1.5, transcript["durationInSeconds"]!.GetValue<double>());
        Assert.Equal("speech-trace", transcript["providerMetadata"]!["callmissed"]!["trace"]!.GetValue<string>());

        using var token = await host.PostAsync("/api/realtime/token/callmissed/voice-model", """
            {"sessionConfig":{"providerOptions":{"callmissed":{"room":"r1","model":"wrong"}}}}
            """, Key("callmissed"));
        var value = JsonNode.Parse(await Body(token))!;
        Assert.Equal("temporary-session", value["token"]!.GetValue<string>());
        Assert.Equal("wss://voice.example.com/session", value["url"]!.GetValue<string>());
        Assert.Equal("no-store", token.Headers.CacheControl!.ToString());
        Assert.Null(value["native_debug"]);

        static HttpResponseMessage Speak(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("test voice", request.Body!["input"]!.GetValue<string>());
            Assert.Equal("alloy", request.Body["voice"]!.GetValue<string>());
            Assert.Equal("soft", request.Body["speaker_style"]!.GetValue<string>());
            return Bytes([1, 2, 3], "audio/mpeg");
        }

        static HttpResponseMessage Transcribe(FixtureHost.UpstreamRequest request)
        {
            Assert.Contains("diarize", request.RawBody);
            Assert.Contains("stt-model", request.RawBody);
            return FixtureHost.Json("""{"language":"en","usage":{"seconds":1.5},"segments":[{"text":"hello","start_second":0,"end_second":1.5}],"trace":"speech-trace"}""");
        }

        static HttpResponseMessage Token(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("voice-model", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("r1", request.Body["room"]!.GetValue<string>());
            return FixtureHost.Json("""{"livekit_token":"temporary-session","ws_url":"wss://voice.example.com/session","expires_in":90,"native_debug":true}""");
        }
    }

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"fixture-{provider}");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAgentAIGateway().AddClankie().AddCallMissed(),
            configureHost: builder => builder.Configuration["Providers:agentaigateway:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["agentaigateway", "clankie", "callmissed", "callmissed-assets"]);

    private static async Task<string> Body(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return body;
    }

    private static HttpResponseMessage Bytes(byte[] data, string mediaType) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } }
    };
}
