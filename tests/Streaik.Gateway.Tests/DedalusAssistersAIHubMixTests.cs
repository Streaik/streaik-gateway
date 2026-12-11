using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class DedalusAssistersAIHubMixTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";
    private static readonly (string, string) Hub = Key("aihubmix"), Assisters = Key("assisters"), Dedalus = Key("dedaluslabs");

    [Theory]
    [InlineData("dedaluslabs", Chat, Chat, false)]
    [InlineData("dedaluslabs", Chat, Chat, true)]
    [InlineData("dedaluslabs", Responses, Chat, false)]
    [InlineData("dedaluslabs", Messages, Chat, true)]
    [InlineData("dedaluslabs", WebChat, Chat, true)]
    [InlineData("assisters", Chat, Chat, false)]
    [InlineData("assisters", Chat, Chat, true)]
    [InlineData("assisters", Responses, Chat, true)]
    [InlineData("assisters", Messages, Chat, false)]
    [InlineData("assisters", WebChat, Chat, true)]
    [InlineData("aihubmix", Chat, Chat, false)]
    [InlineData("aihubmix", Chat, Chat, true)]
    [InlineData("aihubmix", Responses, Responses, false)]
    [InlineData("aihubmix", Responses, Responses, true)]
    [InlineData("aihubmix", Messages, Messages, false)]
    [InlineData("aihubmix", Messages, Messages, true)]
    [InlineData("aihubmix", WebChat, Chat, true)]
    public async Task Text_routes_use_native_protocols_or_the_existing_chat_bridge(string provider, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(r => FixtureHost.Reply(r));
        var body = JsonNode.Parse(ingress switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        body["model"] = $"{provider}/publisher/Model";
        var options = JsonNode.Parse("""{"native":{"values":[false,7,null]},"model":"ignored","stream":false}""");
        if (ingress == WebChat) body["providerMetadata"] = new JsonObject { [provider] = options };
        else { body[provider] = options; body["stream"] = stream; }

        using var response = await host.PostAsync(ingress, body.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(Domain(provider), sent.Host);
        Assert.Equal($"Bearer test-{provider}", sent.Headers["Authorization"]);
        Assert.Equal("publisher/Model", (string?)sent.Body!["model"]);
        Assert.Equal("[false,7,null]", sent.Body["native"]!["values"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Equal(stream, sent.Stream);
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Discovery_preserves_native_ids_and_classifies_media_and_retrieval_models()
    {
        await using var host = await Start(r => r.Host switch
        {
            "api.dedaluslabs.ai" => FixtureHost.Json("""{"data":[{"id":"publisher/Model"}]}"""),
            "api.assisters.dev" => FixtureHost.Json("""{"data":[{"id":"bge-reranker"},{"id":"text-embedding-3-small"}]}"""),
            "aihubmix.com" => FixtureHost.Json("""{"data":[{"id":"gpt-image-1","owned_by":"vendor"},{"id":"sora-2"},{"id":"tts-1"},{"id":"whisper-1"}]}"""),
            _ => throw new InvalidOperationException(r.Host)
        });
        using var response = await host.GetAsync("/v1/models", Hub, Assisters, Dedalus);
        var models = (await Json(response))["data"]!.AsArray();
        Has("dedaluslabs/publisher/Model", "language");
        Has("assisters/bge-reranker", "reranking");
        Has("assisters/text-embedding-3-small", "embedding");
        Has("aihubmix/gpt-image-1", "image");
        Has("aihubmix/sora-2", "video");
        Has("aihubmix/tts-1", "speech");
        Has("aihubmix/whisper-1", "transcription");
        var discovery = host.Requests.Where(r => r.Path == "/v1/models").ToArray();
        Assert.Equal(3, discovery.Length);
        Assert.All(discovery, r => Assert.StartsWith("Bearer test-", r.Headers["Authorization"]));
        void Has(string id, string type) => Assert.Contains(models, m => (string?)m?["id"] == id && (string?)m["type"] == type);
    }

    [Theory]
    [InlineData("assisters")]
    [InlineData("aihubmix")]
    public async Task Embeddings_share_a_native_endpoint_and_preserve_raw_sdk_response(string provider)
    {
        await using var host = await Start(_ => WithHeaders(FixtureHost.Json("""
            {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2},"native_response":{"flag":false}}
            """)));
        using var sdk = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"{{{{provider}}}}/vendor/vector","values":["test"],"providerOptions":{"{{{{provider}}}}":{"native":{"flag":false},"input":"ignored"}}}
            """, Key(provider));
        var output = await GatewayTests.Success(sdk);
        Assert.Contains("native_response", output);
        Assert.Contains("provider-request", output);
        Assert.DoesNotContain("private-cookie", output);
        using var native = await host.PostAsync("/v1/embeddings", $$$$"""
            {"model":"{{{{provider}}}}/vendor/vector","input":"test","{{{{provider}}}}":{"native":{"flag":false}}}
            """, Key(provider));
        Assert.Contains("0.5", await GatewayTests.Success(native));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal("/v1/embeddings", r.Path);
            Assert.Equal(Domain(provider), r.Host);
            Assert.Equal("vendor/vector", (string?)r.Body!["model"]);
            Assert.Equal(false, (bool?)r.Body["native"]!["flag"]);
            Assert.DoesNotContain("ignored", r.Body["input"]!.ToJsonString());
        });
    }

    [Fact]
    public async Task Assisters_rerank_preserves_upstream_order_documents_and_private_fields_are_not_forwarded()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/rerank", r.Path);
            Assert.Equal("vendor/bge-reranker", (string?)r.Body!["model"]);
            Assert.Equal("needle", (string?)r.Body["query"]);
            Assert.Equal("[\"a\",{\"text\":\"b\"}]", r.Body["documents"]!.ToJsonString());
            Assert.Equal(1, (int?)r.Body["top_n"]);
            Assert.Equal(true, (bool?)r.Body["return_documents"]);
            Assert.Equal("[null,false]", r.Body["future"]!.ToJsonString());
            Assert.Null(r.Body["authorization"]);
            return WithHeaders(FixtureHost.Json("""{"id":"rr-1","results":[{"index":1,"relevance_score":0.95,"document":{"text":"b"}}],"trace":{"value":7}}"""));
        });
        using var response = await host.PostAsync("/api/rerank", """
            {"model":"assisters/vendor/bge-reranker","query":"needle","documents":{"type":"object","values":["a",{"text":"b","ignored":1}]},"topN":1,
             "providerOptions":{"assisters":{"top_n":12,"RETURN_DOCUMENTS":true,"future":[null,false],"authorization":"ignore"}}}
            """, Assisters);
        var body = await Json(response);
        Assert.Equal(1, (int?)body["ranking"]![0]!["index"]);
        Assert.Equal("b", (string?)body["providerMetadata"]!["assisters"]!["results"]![0]!["document"]!["text"]);
        Assert.Contains("provider-request", body.ToJsonString());
        Assert.DoesNotContain("private-cookie", body.ToJsonString());

        using var invalid = await host.PostAsync("/api/rerank", """
            {"model":"assisters/bge-reranker","query":"needle","documents":{"type":"object","values":[{"bad":true}]}}
            """, Assisters);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AIHubMix_images_preserve_native_fields_download_urls_without_credentials_and_stream_events()
    {
        await using var host = await Start(r =>
        {
            if (r.Host == "images.example.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                Assert.Equal("/output.png", r.Path);
                return Bytes("image/png");
            }
            Assert.Equal("/v1/images/generations", r.Path);
            Assert.Equal("Bearer test-aihubmix", r.Headers["Authorization"]);
            Assert.Equal("gpt-image-1", (string?)r.Body!["model"]);
            Assert.Equal("b64_json", (string?)r.Body["response_format"]);
            if (r.Stream) return FixtureHost.Sse(
                """{"type":"image_generation.partial_image","partial_image_index":0,"b64_json":"AQID","future":false}""",
                """{"type":"image_generation.completed","b64_json":"AQID","output_format":"png","upstream_trace":{"step":2}}""");
            Assert.Equal(false, (bool?)r.Body["native"]!["flag"]);
            return FixtureHost.Json("""{"data":[{"url":"https://images.example.com/output.png","native_quality":9}],"trace":{"value":7}}""");
        });
        using var response = await host.PostAsync("/api/images", """
            {"model":"aihubmix/gpt-image-1","prompt":"ball","providerOptions":{"aihubmix":{"model":"ignored","native":{"flag":false}}}}
            """, Hub);
        var body = await Json(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)body["images"]![0]);
        Assert.Equal(9, (int?)body["providerMetadata"]!["aihubmix"]!["data"]![0]!["native_quality"]);
        Assert.DoesNotContain("images.example.com", body.ToJsonString());
        using var native = await host.PostAsync("/v1/images/generations", """
            {"model":"aihubmix/gpt-image-1","prompt":"ball","aihubmix":{"native":{"flag":false}}}
            """, Hub);
        Assert.Equal("AQID", (string?)(await Json(native))["data"]![0]!["b64_json"]);

        using var stream = await host.PostAsync("/v1/images/generations", """{"model":"aihubmix/gpt-image-1","prompt":"ball","stream":true,"partial_images":1}""", Hub);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.partial_image", events);
        Assert.Contains("upstream_trace", events);
    }

    [Fact]
    public async Task AIHubMix_image_edits_upload_multipart_images_and_return_inline_output()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"data":[{"b64_json":"AQID","native_quality":9}],"output_format":"png"}
            """));
        using var response = await host.PostAsync("/api/images", """
            {"model":"aihubmix/gpt-image-1","prompt":"add a border",
             "files":[{"type":"file","data":"aW5wdXQtaW1hZ2U=","mediaType":"image/png"}]}
            """, Hub);
        var body = await Json(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)Assert.Single(body["images"]!.AsArray()));
        Assert.Equal(9, (int?)body["providerMetadata"]!["aihubmix"]!["data"]![0]!["native_quality"]);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal("POST", upstream.Method);
        Assert.Equal(Domain("aihubmix"), upstream.Host);
        Assert.Equal("/v1/images/edits", upstream.Path);
        Assert.Equal("Bearer test-aihubmix", upstream.Headers["Authorization"]);
        Assert.Contains("name=model\r\n\r\ngpt-image-1\r\n", upstream.RawBody);
        Assert.Contains("name=prompt\r\n\r\nadd a border\r\n", upstream.RawBody);
        Assert.Contains("name=image;", upstream.RawBody);
        Assert.Contains("Content-Type: image/png", upstream.RawBody);
        Assert.Contains("\r\n\r\ninput-image\r\n", upstream.RawBody);
    }

    [Theory]
    [InlineData("tts-1", false)]
    [InlineData("gpt-4o-mini-tts", true)]
    public async Task AIHubMix_speech_uses_native_sse_or_the_batch_fallback(string model, bool nativeSse)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/audio/speech", r.Path);
            Assert.Equal(model, (string?)r.Body!["model"]);
            Assert.Equal("hello", (string?)r.Body["input"]);
            Assert.Equal("alloy", (string?)r.Body["voice"]);
            Assert.Equal(false, (bool?)r.Body["native"]!["flag"]);
            Assert.Equal(nativeSse ? "sse" : null, (string?)r.Body["stream_format"]);
            return nativeSse ? FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID"}""",
                """{"type":"speech.audio.done","trace":{"raw":true},"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}""") : WithHeaders(Bytes("audio/mpeg"));
        });
        using var response = await host.PostAsync("/v1/audio/speech", $$$$"""
            {"model":"aihubmix/{{{{model}}}}","input":"hello","voice":"alloy","stream_format":"sse","aihubmix":{"VOICE":"ignored","native":{"flag":false}}}
            """, Hub);
        var output = await GatewayTests.Success(response);
        Assert.Contains("AQID", output);
        Assert.Contains("speech.audio.done", output);
        if (nativeSse) Assert.Contains("\"total_tokens\":5", output);
        using var sdk = await host.PostAsync("/api/speech/stream", $$$$"""
            {"model":"aihubmix/{{{{model}}}}","text":[{"type":"text","text":"hel"},{"type":"text","text":"lo"}],"includeRawChunks":true,
             "providerOptions":{"aihubmix":{"native":{"flag":false}}} }
            """, Hub);
        var sdkEvents = await GatewayTests.Success(sdk);
        Assert.Contains("AQID", sdkEvents);
        Assert.Contains(nativeSse ? "trace" : "provider-request", sdkEvents);
    }

    [Theory]
    [InlineData("whisper-1", false)]
    [InlineData("gpt-4o-transcribe", true)]
    public async Task AIHubMix_native_transcription_preserves_multipart_options_and_supports_both_stream_modes(string model, bool native)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/audio/transcriptions", r.Path);
            Assert.Equal("Bearer test-aihubmix", r.Headers["Authorization"]);
            Assert.Contains(model, r.RawBody);
            Assert.Contains("name=future", r.RawBody);
            Assert.Contains("{\"flag\":false}", r.RawBody);
            Assert.Equal(native, r.RawBody!.Contains("name=stream"));
            return native ? FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello"}""",
                    """{"type":"transcript.text.done","text":"hello","upstream_trace":7}""") : FixtureHost.Json("""{"text":"hello"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "sample.wav");
        form.Add(new StringContent($"aihubmix/{model}"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"future":{"flag":false},"model":"ignored","stream":false}"""), "aihubmix");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Hub);
        var events = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
        if (native) Assert.Contains("upstream_trace", events);
    }

    [Fact]
    public async Task AIHubMix_sdk_transcription_reports_normalized_segments_and_raw_body()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/audio/transcriptions", r.Path);
            Assert.Contains("verbose_json", r.RawBody);
            Assert.Contains("name=language", r.RawBody);
            Assert.Contains("en", r.RawBody);
            return WithHeaders(FixtureHost.Json("""
                {"text":"hello","language":"en","duration":1.5,"segments":[{"text":"hello","start":0,"end":1.25,"native_field":true}],"upstream_trace":8}
                """));
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"aihubmix/whisper-1","mediaType":"audio/wav","audio":"AQID","providerOptions":{"aihubmix":{"language":"en","future":7}}}
            """, Hub);
        var body = await Json(response);
        Assert.Equal(1.25, (double?)body["segments"]![0]!["endSecond"]);
        Assert.Equal(8, (int?)body["providerMetadata"]!["aihubmix"]!["upstream_trace"]);
        Assert.Contains("provider-request", body.ToJsonString());
    }

    [Fact]
    public async Task AIHubMix_video_polls_downloads_then_cleans_up_and_keeps_raw_status_metadata()
    {
        var polls = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer test-aihubmix", r.Headers["Authorization"]);
            return (r.Method, r.Path) switch
            {
                ("POST", "/v1/videos") => Created(r),
                ("GET", "/v1/videos/video%201") => FixtureHost.Json(++polls == 1
                    ? """{"status":"in_progress","progress":51}""" : """{"status":"completed","native_trace":[false,1]}"""),
                ("GET", "/v1/videos/video%201/content") => Bytes("video/mp4"),
                ("DELETE", "/v1/videos/video%201") => FixtureHost.Json("""{"error":{"message":"cleanup failed"}}""", HttpStatusCode.ServiceUnavailable),
                _ => throw new InvalidOperationException($"{r.Method} {r.Path}")
            };

            static HttpResponseMessage Created(FixtureHost.UpstreamRequest sent)
            {
                Assert.Equal("sora-2", (string?)sent.Body!["model"]);
                Assert.Equal("4", (string?)sent.Body["seconds"]);
                Assert.Equal("1280x720", (string?)sent.Body["size"]);
                Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body["input_reference"]!["image_url"]);
                Assert.Equal("[false,null]", sent.Body["native"]!.ToJsonString());
                return WithHeaders(FixtureHost.Json("""{"id":"video 1","status":"queued","native_creation":1}"""));
            }
        });
        using var create = await host.PostAsync("/api/videos", """
            {"model":"aihubmix/sora-2","prompt":"animated text","duration":4,"resolution":"1280x720",
             "image":{"type":"file","mediaType":"image/png","data":"AQID"},"providerOptions":{"aihubmix":{"native":[false,null],"SECONDS":9}}}
            """, Hub);
        var start = await Json(create);
        Assert.Equal(1, (int?)start["providerMetadata"]!["aihubmix"]!["native_creation"]);
        var path = $"/api/videos/{(string?)start["operation"]}";
        using var pending = await host.GetAsync(path, Hub);
        Assert.Equal(51, (int?)(await Json(pending))["providerMetadata"]!["aihubmix"]!["progress"]);
        using var done = await host.GetAsync(path, Hub);
        var result = await Json(done);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Contains("video deletion", result["warnings"]!.ToJsonString());
        Assert.Equal("[false,1]", result["providerMetadata"]!["aihubmix"]!["native_trace"]!.ToJsonString());
        using var invalid = await host.GetAsync("/api/videos/aihubmix/invalid", Hub);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.Equal(5, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> router)
        => FixtureHost.StartAsync(router, configure: services => services.AddStreaikReferences(), dedalusAssistersAIHubMix: true);

    private static (string, string) Key(string provider) => ($"x-{provider}-key", $"test-{provider}");
    private static string Domain(string provider) => provider switch
    {
        "dedaluslabs" => "api.dedaluslabs.ai", "assisters" => "api.assisters.dev", _ => "aihubmix.com"
    };

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage WithHeaders(HttpResponseMessage response)
    {
        response.Headers.Add("x-request-id", "provider-request");
        response.Headers.Add("Set-Cookie", "private-cookie=1");
        return response;
    }

    private static HttpResponseMessage Bytes(string contentType) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } }
    };
}
