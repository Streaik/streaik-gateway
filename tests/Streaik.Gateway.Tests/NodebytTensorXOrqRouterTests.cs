using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Nodebyt;
using Streaik.Providers.OrqRouter;
using Streaik.Providers.TensorX;

namespace Streaik.Gateway.Tests;

public sealed class NodebytTensorXOrqRouterTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Opaque = """{"nested":[null,false,9007199254740993,{"empty":[]}]}""";
    private const string Catalog = """{"data":[{"id":"team/Model","owned_by":"team","context_length":8192},{"id":"team/Voice","model_type":"text-to-speech"},{"id":"team/Listen","type":"asr"},{"id":"team/Draw","type":"image_generation"}]}""";

    [Fact]
    public async Task Discovery_requires_credentials_and_preserves_native_model_ids_and_types()
    {
        await using var host = await Start(_ => FixtureHost.Json(Catalog));
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(unkeyed))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("nodebyt"), Key("tensorx"), Key("orqrouter"));
        var catalog = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(catalog, row => (string?)row!["id"] == id)!;
        Assert.Equal(8192, (int?)Model("nodebyt/team/Model")["context_window"]);
        Assert.Equal("speech", (string?)Model("tensorx/team/Voice")["type"]);
        Assert.Equal("transcription", (string?)Model("tensorx/team/Listen")["type"]);
        Assert.Equal("image", (string?)Model("orqrouter/team/Draw")["type"]);
        Assert.Equal("/v2/router/models", Assert.Single(host.Requests, r => r.Host == "my.orq.ai").Path);
        Assert.All(host.Requests.Where(r => r.Host != "my.orq.ai" && r.Path != "/v1/model/info"), r => Assert.Equal("/v1/models", r.Path));
        Assert.Equal("api.tensorx.ai", Assert.Single(host.Requests, r => r.Path == "/v1/model/info").Host);
    }

    [Theory]
    [InlineData("nodebyt", Chat, false, Chat)]
    [InlineData("nodebyt", Chat, true, Chat)]
    [InlineData("nodebyt", Responses, false, Responses)]
    [InlineData("nodebyt", Responses, true, Responses)]
    [InlineData("nodebyt", Messages, false, Messages)]
    [InlineData("nodebyt", Messages, true, Messages)]
    [InlineData("nodebyt", Web, true, Chat)]
    [InlineData("tensorx", Chat, false, Chat)]
    [InlineData("tensorx", Responses, false, Chat)]
    [InlineData("tensorx", Responses, true, Chat)]
    [InlineData("tensorx", Messages, true, Messages)]
    [InlineData("tensorx", Web, true, Chat)]
    [InlineData("orqrouter", Chat, false, "/v3/router/chat/completions")]
    [InlineData("orqrouter", Chat, true, "/v3/router/chat/completions")]
    [InlineData("orqrouter", Responses, false, "/v3/router/responses")]
    [InlineData("orqrouter", Responses, true, "/v3/router/responses")]
    [InlineData("orqrouter", Messages, true, "/v3/anthropic/v1/messages")]
    [InlineData("orqrouter", Web, true, "/v3/router/responses")]
    public async Task Text_uses_the_expected_protocol_and_forwards_scoped_options(string provider, string route, bool stream, string path)
    {
        await using var host = await Start(r => r.Method == "GET" ? FixtureHost.Json(Catalog) : FixtureHost.Reply(r with
        {
            Path = r.Path.EndsWith("/responses", StringComparison.Ordinal) ? Responses : r.Path.EndsWith("/messages", StringComparison.Ordinal) ? Messages : Chat
        }));
        var body = GatewayTests.Request(route, provider + "/team/Model", stream);
        body[route == Web ? "providerMetadata" : "providerOptions"] = new JsonObject
        {
            [provider] = JsonNode.Parse($$$"""{"future":{{{Opaque}}},"model":"other","stream":false,"authorization":"fake"}""")
        };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(path.EndsWith("/messages", StringComparison.Ordinal) && stream ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(path, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("team/Model", (string?)sent.Body!["model"]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["authorization"]);
        if (path.EndsWith("/messages", StringComparison.Ordinal)) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("tensorx", "/v1/embeddings", "/api/embeddings")]
    [InlineData("orqrouter", "/v3/router/embeddings", "/v1/embeddings")]
    public async Task Embeddings_keep_input_and_native_metadata(string provider, string path, string route)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"object":"list","model":"team/Embed","data":[{"object":"embedding","embedding":[0.125],"index":0}],
             "usage":{"prompt_tokens":2,"total_tokens":2},"trace":{{{Opaque}}}}
            """));
        var field = route.StartsWith("/v1", StringComparison.Ordinal) ? "input" : "values";
        using var response = await host.PostAsync(route, $$$"""
            {"model":"{{{provider}}}/team/Embed","{{{field}}}":["hello"],
             "providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"input":["ignore"]}} }
            """, Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.125", wire);
        Assert.Contains(Opaque, wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal("hello", (string?)sent.Body!["input"]![0]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
    }

    [Theory]
    [InlineData("tensorx", "/v1/audio/speech")]
    [InlineData("orqrouter", "/v3/router/audio/speech")]
    public async Task Speech_preserves_batch_audio_and_adapts_it_to_OpenAI_SSE(string provider, string path)
    {
        await using var host = await Start(_ => Bytes("application/octet-stream"));
        using var sdk = await host.PostAsync("/api/speech", $$$"""
            {"model":"{{{provider}}}/team/Voice","text":"hello","voice":"native","outputFormat":"wav",
             "providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"input":"ignore","stream":true}} }
            """, Key(provider));
        Assert.Contains("AQID", await GatewayTests.Success(sdk));
        using var native = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"{{{provider}}}/team/Voice","input":"hello","voice":"native","response_format":"wav","stream_format":"sse",
             "providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"model":"other","streaming":true}} }
            """, Key(provider));
        var wire = await GatewayTests.Success(native);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.Contains("audio/wav", wire);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal(path, r.Path);
            Assert.Equal("team/Voice", (string?)r.Body!["model"]);
            Assert.Equal("hello", (string?)r.Body["input"]);
            Assert.Equal("native", (string?)r.Body["voice"]);
            Assert.Equal("wav", (string?)r.Body["response_format"]);
            Assert.Equal(Opaque, r.Body["future"]!.ToJsonString());
            Assert.Null(r.Body["stream_format"]);
            Assert.Null(r.Body["stream"]);
            Assert.Null(r.Body["streaming"]);
        });
    }

    [Theory]
    [InlineData("tensorx", "/v1/audio/transcriptions")]
    [InlineData("orqrouter", "/v3/router/audio/transcriptions")]
    public async Task Transcription_preserves_raw_metadata_timestamps_and_batch_backed_OpenAI_SSE(string provider, string path)
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"text":"hello","language":"en","duration":1.5,"segments":[{"text":"hello","start_second":0.25,"endSecond":1.5}],
             "trace":{{{Opaque}}},"api_key":"fixture-{{{provider}}}"}
            """));
        using var sdk = await host.PostAsync("/api/transcriptions", $$$"""
            {"model":"{{{provider}}}/team/Listen","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"timestamp_granularities":["segment"],"model":"ignore"}} }
            """, Key(provider));
        var parsed = await Read(sdk);
        Assert.Equal("hello", (string?)parsed["text"]);
        Assert.Equal(0.25, (double?)parsed["segments"]![0]!["startSecond"]);
        Assert.Equal(Opaque, parsed["providerMetadata"]![provider]!["trace"]!.ToJsonString());
        Assert.DoesNotContain("fixture-" + provider, parsed.ToJsonString());
        Assert.Contains("timestamp_granularities[]", Assert.Single(host.Requests).RawBody!);

        using var form = new MultipartFormDataContent();
        form.Add(Bytes("audio/wav").Content, "file", "clip.wav");
        form.Add(new StringContent(provider + "/team/Listen"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$$"""{"{{{provider}}}":{"future":{{{Opaque}}},"model":"ignore"}}"""), "providerOptions");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = form };
        request.Headers.Add(Key(provider).Item1, Key(provider).Item2);
        using var native = await host.Client.SendAsync(request);
        var wire = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);

        Assert.All(host.Requests, r =>
        {
            Assert.Equal(path, r.Path);
            Assert.Contains("team/Listen", r.RawBody!);
            Assert.Contains(Opaque, r.RawBody!);
            Assert.DoesNotContain("ignore", r.RawBody!);
            Assert.DoesNotContain("name=stream", r.RawBody!);
        });
    }

    [Fact]
    public async Task TensorX_SDK_transcription_stream_keeps_segment_metadata_and_raw_chunks()
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"text":"hello","language":"en","duration":1.5,"segments":[{"text":"hello","start_second":0.25,"end_second":1.5}],"trace":{{{Opaque}}}}
            """));
        using var response = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"tensorx/team/Listen","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Key("tensorx"));
        var wire = await GatewayTests.Success(response);
        var finish = GatewayTests.Part(wire, "finish");
        Assert.Equal("en", (string?)finish["language"]);
        Assert.Equal(1.5, (double?)finish["segments"]![0]!["endSecond"]);
        Assert.Equal(Opaque, GatewayTests.Part(wire, "raw")["rawValue"]!["trace"]!.ToJsonString());
    }

    [Fact]
    public async Task OrqRouter_reranks_and_keeps_raw_provider_details()
    {
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"id":"r1","results":[{"index":0,"relevance_score":0.2},{"index":1,"relevance_score":0.9,"native":{{{Opaque}}}}],"usage":{"billable":2}}
            """));
        using var response = await host.PostAsync("/api/rerank", $$$"""
            {"model":"orqrouter/team/Rank","query":"hello","topN":1,"documents":{"type":"text","values":["first","second"]},
             "providerOptions":{"orqrouter":{"future":{{{Opaque}}},"top_n":2,"model":"other"}} }
            """, Key("orqrouter"));
        var wire = await Read(response);
        Assert.Equal(1, (int?)Assert.Single(wire["ranking"]!.AsArray())!["index"]);
        Assert.Equal(Opaque, wire["providerMetadata"]!["orqrouter"]!["results"]![1]!["native"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v3/router/rerank", sent.Path);
        Assert.Equal("team/Rank", (string?)sent.Body!["model"]);
        Assert.Equal(1, (int?)sent.Body["top_n"]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
    }

    [Fact]
    public async Task OrqRouter_dispatches_image_operations_and_inlines_assets_without_forwarding_auth()
    {
        const string url = "https://assets.example.test/example.png?sig=private";
        await using var host = await Start(r => r.Host == "assets.example.test" ? Bytes("image/png") : FixtureHost.Json($$$"""
            {"created":1,"data":[{"image":"{{{url}}}","diagnostic":{{{Opaque}}}},{"b64_json":"AQID"}],"trace":{"url":"{{{url}}}","authorization":"fixture-orqrouter"}}
            """));
        const string file = """{"type":"file","data":"AQID","mediaType":"image/png"}""";
        foreach (var (fields, operation) in new[]
        {
            ("\"prompt\":\"draw\",\"aspectRatio\":\"16:9\"", "generations"),
            ($"\"files\":[{file}]", "variations"),
            ($"\"prompt\":\"edit\",\"files\":[{file}],\"mask\":{file}", "edits")
        })
        {
            using var response = await host.PostAsync("/api/images", $$$"""
                {"model":"orqrouter/team/Draw",{{{fields}}},"providerOptions":{"orqrouter":{"future":{{{Opaque}}},"model":"ignore"}} }
                """, Key("orqrouter"));
            var wire = await GatewayTests.Success(response);
            Assert.Contains("data:image/png;base64,AQID", wire);
            Assert.DoesNotContain("sig=private", wire);
            Assert.DoesNotContain("fixture-orqrouter", wire);
            var metadata = JsonNode.Parse(wire)!["providerMetadata"]!["orqrouter"]!;
            Assert.Equal(Opaque, metadata["data"]![0]!["diagnostic"]!.ToJsonString());
            Assert.Equal("/v3/router/images/" + operation, host.Requests.Last(r => r.Host == "my.orq.ai").Path);
        }
        Assert.Equal("1536x1024", (string?)host.Requests.First().Body!["size"]);
        Assert.Contains("name=image;", host.Requests.Single(r => r.Path.EndsWith("/variations")).RawBody!);
        Assert.Contains("name=mask;", host.Requests.Single(r => r.Path.EndsWith("/edits")).RawBody!);
        Assert.All(host.Requests.Where(r => r.Method == "POST"), r => Assert.Contains(Opaque, r.RawBody!));

        using var stream = await host.PostAsync("/v1/images/generations", """
            {"model":"orqrouter/team/Draw","prompt":"draw","stream":true}
            """, Key("orqrouter"));
        var events = await GatewayTests.Success(stream);
        Assert.Equal(2, events.Split('\n').Count(line => line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("image_generation.completed")));
        Assert.DoesNotContain("partial_image", events);
        Assert.DoesNotContain("sig=private", events);
        Assert.False(host.Requests.Last(r => r.Method == "POST").Stream);
    }

    [Fact]
    public async Task OrqRouter_native_multipart_variation_keeps_scoped_options()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"data":[{"b64_json":"AQID"}]}"""));
        using var form = new MultipartFormDataContent();
        form.Add(Bytes("image/png").Content, "image", "reference.png");
        form.Add(new StringContent("orqrouter/team/Draw"), "model");
        form.Add(new StringContent($$$"""{"orqrouter":{"future":{{{Opaque}}},"model":"ignore"}}"""), "providerOptions");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/edits") { Content = form };
        var key = Key("orqrouter");
        request.Headers.Add(key.Item1, key.Item2);
        using var response = await host.Client.SendAsync(request);
        Assert.Contains("AQID", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v3/router/images/variations", sent.Path);
        Assert.Contains("team/Draw", sent.RawBody!);
        Assert.Contains(Opaque, sent.RawBody!);
        Assert.DoesNotContain("ignore", sent.RawBody!);
        Assert.DoesNotContain("name=prompt", sent.RawBody!);
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static HttpResponseMessage Bytes(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(r =>
        {
            var provider = r.Host switch
            {
                "api.nodebyt.com" => "nodebyt", "api.tensorx.ai" => "tensorx", "my.orq.ai" => "orqrouter", "assets.example.test" => null,
                _ => throw new InvalidOperationException(r.Host)
            };
            if (provider is null) Assert.False(r.Headers.ContainsKey("Authorization"));
            else Assert.Equal("Bearer fixture-" + provider, r.Headers["Authorization"]);
            return reply(r);
        }, configure: services => services.AddNodebyt().AddTensorX().AddOrqRouter(),
        additionalHttpClients: ["nodebyt", "tensorx", "orqrouter", "orqrouter-assets"]);
}
