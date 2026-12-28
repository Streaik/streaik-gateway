using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Swarms;
using Streaik.Providers.Telnyx;
using Streaik.Providers.TrueFoundry;

namespace Streaik.Gateway.Tests;

public sealed class SwarmsTelnyxTrueFoundryTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Opaque = """{"nested":[null,false,9007199254740993,{"empty":[]}]}""";

    [Fact]
    public async Task Discovery_is_key_scoped_and_keeps_model_and_voice_ids()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models/available" => FixtureHost.Json("""{"success":true,"models":{"data":["lab/text",{"model_name":"lab/Model","context_window":8000,"output_tokens":512,"input_price":"0.000002","pricing":{"output":0.000003}}]}}"""),
            "/v2/ai/models" => FixtureHost.Json("""{"data":[{"id":"lab/Chat"},{"id":"telnyx/decision-pro","owned_by":"Telnyx"}]}"""),
            "/v2/ai/openai/embeddings/models" => FixtureHost.Json("""{"data":[{"id":"lab/Chat"},{"id":"lab/Embed"}]}"""),
            "/v2/text-to-speech/voices" => FixtureHost.Json("""{"voices":[{"voice_id":"Vendor.Model.Voice","provider":"Vendor","name":"Fixture Voice","language":"en","hosted":true}]}"""),
            "/models" => FixtureHost.Json("""{"data":[{"id":"team/image","model_type":"text-to-image"},{"id":"team/chat","context_length":24000}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(unkeyed))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("swarms"), Key("telnyx"), Key("truefoundry"));
        var catalog = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id, string type) => Assert.Single(catalog, row => (string?)row!["id"] == id && (string?)row["type"] == type)!;
        Assert.Equal(8000, (int?)Model("swarms/lab/Model", "language")["context_window"]);
        Assert.Equal(0.000002m, (decimal?)Model("swarms/lab/Model", "language")["pricing"]!["input"]);
        Assert.Equal("Fixture Voice", (string?)Model("telnyx/text-to-speech/Vendor.Model.Voice", "speech")["name"]);
        Model("telnyx/decision-pro", "decision");
        Model("telnyx/openai/whisper-large-v3-turbo", "transcription");
        Model("telnyx/lab/Chat", "language");
        Model("telnyx/lab/Chat", "embedding");
        Model("truefoundry/team/image", "image");
        Assert.Equal(24000, (int?)Model("truefoundry/team/chat", "language")["context_window"]);
        Assert.Equal(5, host.Requests.Count);
    }

    [Theory]
    [InlineData("swarms", Chat, false, Chat)]
    [InlineData("swarms", Chat, true, Chat)]
    [InlineData("swarms", Responses, true, Chat)]
    [InlineData("swarms", Messages, false, Chat)]
    [InlineData("swarms", Web, true, Chat)]
    [InlineData("telnyx", Chat, true, "/v2/ai/chat/completions")]
    [InlineData("telnyx", Responses, false, "/v2/ai/openai/responses")]
    [InlineData("telnyx", Responses, true, "/v2/ai/openai/responses")]
    [InlineData("telnyx", Messages, true, "/v2/ai/anthropic/v1/messages")]
    [InlineData("telnyx", Web, true, "/v2/ai/chat/completions")]
    [InlineData("truefoundry", Chat, false, "/chat/completions")]
    [InlineData("truefoundry", Responses, true, "/responses")]
    [InlineData("truefoundry", Messages, false, "/messages")]
    [InlineData("truefoundry", Web, true, "/responses")]
    public async Task Text_uses_the_expected_wire_and_preserves_native_input(string provider, string route, bool stream, string path)
    {
        await using var host = await Start(r => FixtureHost.Reply(r with
        {
            Path = r.Path.EndsWith("/responses", StringComparison.Ordinal) ? Responses : r.Path.EndsWith("/messages", StringComparison.Ordinal) ? Messages : Chat
        }));
        var body = GatewayTests.Request(route, provider + "/lab/Model", stream);
        var opts = JsonNode.Parse($$$"""{"future":{{{Opaque}}},"model":"other","stream":false,"authorization":"fake"}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = opts };
        else body["providerOptions"] = new JsonObject { [provider] = opts };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), Key(provider == "swarms" ? "telnyx" : "swarms"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(path.EndsWith("/messages", StringComparison.Ordinal) && stream ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("lab/Model", (string?)sent.Body!["model"]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["providerOptions"]);
        Assert.False(sent.Headers.ContainsKey(Key(provider == "swarms" ? "telnyx" : "swarms").Item1));
        if (path.EndsWith("/messages", StringComparison.Ordinal)) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("telnyx", "/v2/ai/openai/embeddings", "/api/embeddings")]
    [InlineData("telnyx", "/v2/ai/openai/embeddings", "/v1/embeddings")]
    [InlineData("truefoundry", "/embeddings", "/api/embeddings")]
    [InlineData("truefoundry", "/embeddings", "/v1/embeddings")]
    public async Task Embeddings_use_native_endpoints(string provider, string upstream, string route)
    {
        await using var host = await Start(r => FixtureHost.Json("""{"object":"list","model":"lab/embed","data":[{"object":"embedding","embedding":[0.125],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{"tier":7}}"""));
        var field = route.StartsWith("/v1", StringComparison.Ordinal) ? "input" : "values";
        using var response = await host.PostAsync(route, $$$"""{"model":"{{{provider}}}/lab/embed","{{{field}}}":["hello"],"providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"input":["ignore"]} }}""", Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.125", wire);
        Assert.Contains("diagnostics", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal("hello", (string?)sent.Body!["input"]![0]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
    }

    [Fact]
    public async Task Telnyx_synthesizes_voice_and_preserves_native_settings()
    {
        await using var host = await Start(_ => Bytes("audio/wav"));
        using var sdk = await host.PostAsync("/api/speech", $$$"""
            {"model":"telnyx/text-to-speech/Vendor.Model.Voice","text":"hello","speed":1.2,"language":"en",
             "providerOptions":{"telnyx":{"voice_settings":{"pitch":{{{Opaque}}},"speed":9},"text":"ignored","output_type":"ignored","future":true} }}
            """, Key("telnyx"));
        Assert.Contains("AQID", await GatewayTests.Success(sdk));
        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"telnyx/text-to-speech","input":"hello","voice":"Vendor.Model.Voice","stream_format":"sse"}""", Key("telnyx"));
        var stream = await GatewayTests.Success(native);
        Assert.Contains("speech.audio.delta", stream);
        Assert.Contains("speech.audio.done", stream);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal("/v2/text-to-speech/speech", r.Path);
            Assert.Equal("Vendor.Model.Voice", (string?)r.Body!["voice"]);
            Assert.Equal("hello", (string?)r.Body["text"]);
            Assert.Equal("binary_output", (string?)r.Body["output_type"]);
            Assert.Null(r.Body["stream_format"]);
        });
        var sent = host.Requests.First().Body!;
        Assert.Equal("en", (string?)sent["language"]);
        Assert.Equal(1.2, (double?)sent["voice_settings"]!["speed"]);
        Assert.Equal(Opaque, sent["voice_settings"]!["pitch"]!.ToJsonString());
    }

    [Theory]
    [InlineData("/api/decisions", "judge")]
    [InlineData("/v1/decisions", "question-0")]
    public async Task Telnyx_decisions_use_the_native_model_and_keep_safe_raw_metadata(string route, string id)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v2/ai/typesafe/v1/systemone", r.Path);
            Assert.Equal("telnyx/decision-flash", (string?)r.Body!["model"]);
            Assert.Equal("context", (string?)r.Body["state"]);
            Assert.Equal("noul", (string?)r.Body["questions"]![id]!["type"]);
            return FixtureHost.Json($$$"""
                {"model":"telnyx/decision-flash","answers":{"{{{id}}}":{"type":"noul","noul":0.8}},"usage":{"input_tokens":4,"output_tokens":1},
                 "trace":{{{Opaque}}},"api_key":"fixture-telnyx","debug":"Bearer fixture-telnyx"}
                """);
        });
        var body = route.StartsWith("/v1", StringComparison.Ordinal)
            ? """{"model":"telnyx/decision-flash","input":"context","questions":[{"type":"predicate","name":"judge","instructions":"Is it relevant?"}]}"""
            : """{"model":"telnyx/decision-flash","state":[{"type":"text","text":"context"}],"questions":{"judge":{"type":"boolean","instructions":"Is it relevant?"}}}""";
        using var response = await host.PostAsync(route, body, Key("telnyx"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.8", wire);
        Assert.DoesNotContain("fixture-telnyx", wire);
        Assert.Equal(Opaque, JsonNode.Parse(wire)!["providerMetadata"]!["telnyx"]!["trace"]!.ToJsonString());
    }

    [Theory]
    [InlineData("telnyx", "openai/whisper-large-v3-turbo", "/v2/ai/audio/transcriptions", false)]
    [InlineData("telnyx", "openai/whisper-large-v3-turbo", "/v2/ai/audio/transcriptions", true)]
    [InlineData("truefoundry", "lab/whisper", "/audio/transcriptions", false)]
    [InlineData("truefoundry", "lab/whisper", "/audio/transcriptions", true)]
    public async Task Transcription_preserves_batch_and_streaming_behavior(string provider, string model, string path, bool stream)
    {
        await using var host = await Start(r => provider == "truefoundry" && r.RawBody!.Contains("name=stream", StringComparison.Ordinal)
            ? FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello"}""", """{"type":"transcript.text.done","text":"hello","future":{"tier":7}}""")
            : FixtureHost.Json("""{"text":"hello","language":"en","duration":1.5,"segments":[{"text":"hello","start":0,"end":1.5}],"future":{"tier":7}}"""));
        if (!stream)
        {
            using var sdk = await host.PostAsync("/api/transcriptions", $$$"""
                {"model":"{{{provider}}}/{{{model}}}","audio":"AQID","mediaType":"audio/wav","providerOptions":{"{{{provider}}}":{"future":{{{Opaque}}},"model":"ignored"} }}
                """, Key(provider));
            var parsed = await Read(sdk);
            Assert.Equal("hello", (string?)parsed["text"]);
            Assert.Equal(7, (int?)parsed["providerMetadata"]![provider]!["future"]!["tier"]);
            Assert.Contains(Opaque, Assert.Single(host.Requests).RawBody!);
        }
        else
        {
            using var form = new MultipartFormDataContent();
            form.Add(Bytes("audio/wav").Content, "file", "clip.wav");
            form.Add(new StringContent(provider + "/" + model), "model");
            form.Add(new StringContent("true"), "stream");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = form };
            var key = Key(provider);
            request.Headers.Add(key.Item1, key.Item2);
            using var response = await host.Client.SendAsync(request);
            var wire = await GatewayTests.Success(response);
            Assert.Contains("transcript.text.delta", wire);
            Assert.Contains("transcript.text.done", wire);
            Assert.Contains("hello", wire);
            Assert.Equal(provider == "truefoundry", Assert.Single(host.Requests).RawBody!.Contains("name=stream", StringComparison.Ordinal));
        }
        Assert.Equal(path, Assert.Single(host.Requests).Path);
        Assert.Contains(model, Assert.Single(host.Requests).RawBody!);
    }

    [Fact]
    public async Task TrueFoundry_rerank_preserves_native_request_and_response_details()
    {
        await using var host = await Start(r => FixtureHost.Json("""{"id":"r1","results":[{"index":1,"relevance_score":0.9,"native":[null,false]}],"usage":{"billable":2}}"""));
        using var response = await host.PostAsync("/api/rerank", $$$"""
            {"model":"truefoundry/team/ranker","query":"hello","topN":1,"documents":{"type":"text","values":["first","second"]},
             "providerOptions":{"truefoundry":{"future":{{{Opaque}}},"top_n":2,"model":"other"} }}
            """, Key("truefoundry"));
        var wire = await Read(response);
        Assert.Equal(1, (int?)wire["ranking"]![0]!["index"]);
        Assert.Equal("[null,false]", wire["providerMetadata"]!["truefoundry"]!["results"]![0]!["native"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v2/rerank", sent.Path);
        Assert.Equal("team/ranker", (string?)sent.Body!["model"]);
        Assert.Equal(1, (int?)sent.Body["top_n"]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
    }

    [Fact]
    public async Task TrueFoundry_speech_uses_native_binary_and_sse_transports()
    {
        await using var host = await Start(r => r.Stream ? FixtureHost.Sse(
            """{"type":"speech.audio.delta","audio":"AQID","future":[null,5]}""",
            """{"type":"speech.audio.done","usage":{"input_tokens":5},"trace":{"done":true}}""") : Bytes("audio/wav"));
        using var sdk = await host.PostAsync("/api/speech", """{"model":"truefoundry/team/tts","text":"hello","voice":"test"}""", Key("truefoundry"));
        Assert.Contains("AQID", await GatewayTests.Success(sdk));
        using var sse = await host.PostAsync("/v1/audio/speech", """{"model":"truefoundry/team/tts","input":"hello","voice":"test","stream_format":"sse","truefoundry":{"native":[false,null]}}""", Key("truefoundry"));
        var stream = await GatewayTests.Success(sse);
        Assert.Contains("AQID", stream);
        Assert.Contains("speech.audio.done", stream);
        Assert.Contains("future", stream);
        Assert.Contains("trace", stream);
        Assert.All(host.Requests, r => Assert.Equal("/audio/speech", r.Path));
        Assert.Equal("sse", (string?)host.Requests.Last().Body!["stream_format"]);
        Assert.Equal("[false,null]", host.Requests.Last().Body!["native"]!.ToJsonString());
    }

    [Fact]
    public async Task TrueFoundry_selects_variations_only_for_single_vercel_reference_and_inlines_downloads()
    {
        const string url = "https://assets.example.test/example.png?sig=private";
        await using var host = await Start(r => r.Host == "assets.example.test" ? Bytes("image/png") : FixtureHost.Json($$$"""
            {"created":1,"data":[{"url":"{{{url}}}","diagnostic":{{{Opaque}}}}],"trace":{"url":"{{{url}}}","authorization":"fixture-truefoundry"}}
            """));
        const string file = """{"type":"file","data":"AQID","mediaType":"image/png"}""";
        foreach (var (fields, path) in new[]
        {
            ("\"prompt\":\"draw\",\"aspectRatio\":\"16:9\"", "/images/generations"),
            ($"\"files\":[{file}]", "/images/variations"),
            ($"\"prompt\":\"edit\",\"files\":[{file},{file}]", "/images/edits")
        })
        {
            using var response = await host.PostAsync("/api/images", $$$"""
                {"model":"truefoundry/team/images",{{{fields}}},"providerOptions":{"truefoundry":{"future":{{{Opaque}}},"model":"ignored"} }}
                """, Key("truefoundry"));
            var wire = await GatewayTests.Success(response);
            Assert.Contains("data:image/png;base64,AQID", wire);
            Assert.DoesNotContain("sig=private", wire);
            Assert.DoesNotContain("fixture-truefoundry", wire);
            Assert.Equal(Opaque, JsonNode.Parse(wire)!["providerMetadata"]!["truefoundry"]!["data"]![0]!["diagnostic"]!.ToJsonString());
            Assert.Equal(path, host.Requests.Last(r => r.Host == "gateway.truefoundry.ai").Path);
        }
        Assert.Equal("1536x1024", (string?)host.Requests.First().Body!["size"]);
        var variation = Assert.Single(host.Requests, r => r.Path == "/images/variations");
        Assert.Contains("name=image;", variation.RawBody!);
        Assert.DoesNotContain("name=prompt", variation.RawBody!);
        Assert.Contains(Opaque, variation.RawBody!);
        Assert.All(host.Requests.Where(r => r.Host == "assets.example.test"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TrueFoundry_images_keep_native_sse_and_do_not_fake_completion(bool edit, bool error)
    {
        var terminal = edit ? "image_edit.completed" : "image_generation.completed";
        await using var host = await Start(_ => error ? FixtureHost.Sse("""{"type":"error","error":{"message":"fixture-truefoundry"}}""")
            : FixtureHost.Sse($$$"""{"type":"{{{terminal}}}","b64_json":"AQID","trace":{{{Opaque}}}}"""));
        var path = edit ? "/v1/images/edits" : "/v1/images/generations";
        var input = edit ? ",\"images\":[{\"image_url\":\"data:image/png;base64,AQID\"}]" : "";
        using var response = await host.PostAsync(path, $$$"""
            {"model":"truefoundry/team/images","prompt":"draw","stream":true,"providerOptions":{"truefoundry":{"future":{{{Opaque}}},"stream":false}}{{{input}}}}
            """, Key("truefoundry"));
        var wire = await response.Content.ReadAsStringAsync();
        if (error)
        {
            Assert.DoesNotContain(terminal, wire);
            Assert.DoesNotContain("fixture-truefoundry", wire);
            Assert.Contains("error", wire, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.True(response.IsSuccessStatusCode, wire);
            Assert.Contains(terminal, wire);
            Assert.Contains(Opaque, wire);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path[3..], sent.Path);
        Assert.True(sent.Stream);
        Assert.True((bool?)sent.Body!["stream"]);
        Assert.Equal(Opaque, sent.Body["future"]!.ToJsonString());
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static (string, string) Key(string id) => ($"x-{id}-key", $"fixture-{id}");

    private static HttpResponseMessage Bytes(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(r =>
        {
            if (r.Host == "api.swarms.world")
            {
                Assert.Equal("fixture-swarms", r.Headers["x-api-key"]);
                Assert.False(r.Headers.ContainsKey("Authorization"));
            }
            else if (r.Host is "gateway.truefoundry.ai" or "api.telnyx.com")
            {
                Assert.Equal(r.Host == "api.telnyx.com" ? "Bearer fixture-telnyx" : "Bearer fixture-truefoundry", r.Headers["Authorization"]);
                Assert.False(r.Headers.ContainsKey("x-api-key"));
            }
            return reply(r);
        }, configure: services => services.AddSwarms().AddTelnyx().AddTrueFoundry(),
        additionalHttpClients: ["swarms", "telnyx", "truefoundry", "truefoundry-assets"]);
}
