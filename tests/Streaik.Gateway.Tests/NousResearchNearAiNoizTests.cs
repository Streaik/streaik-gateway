using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.NEARAI;
using Streaik.Providers.Noiz;
using Streaik.Providers.NousResearch;

namespace Streaik.Gateway.Tests;

public sealed class NousResearchNearAiNoizTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Near = "cloud-api.near.ai", Noiz = "noiz.ai", Nous = "inference-api.nousresearch.com";
    private const string Future = """{"values":[false,null,9007199254740993]}""";

    [Fact]
    public async Task Catalog_lists_static_models_pricing_and_paginated_voices()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Near, "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"vendor/chat","owned_by":"vendor","context_length":12345,"pricing":{"input":2.5,"output":5}},
                    {"id":"vendor/flux"},{"id":"vendor/whisper"},{"id":"vendor/reranker"},{"id":"vendor/embed"}]}
                """),
            (Noiz, "/v1/voices?voice_type=custom&skip=0&limit=100") => FixtureHost.Json("""
                {"code":0,"data":{"total_count":101,"voices":[{"voice_id":"custom-a","display_name":"Custom A","labels":"en, narration"}]}}
                """),
            (Noiz, "/v1/voices?voice_type=custom&skip=100&limit=100") => FixtureHost.Json("""
                {"data":{"total_count":101,"voices":[{"voice_id":"custom-b"}]}}
                """),
            (Noiz, "/v1/voices?voice_type=built-in&skip=0&limit=100") => FixtureHost.Json("""
                {"data":{"total_count":2,"voices":[{"voice_id":"custom-a"},{"voice_id":"public-a","display_name":"Public A"}]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }, allowGuestListing: true);

        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Equal("noiz/guest-text-to-speech", (string?)Assert.Single((await Body(anonymous))["data"]!.AsArray())!["id"]);
        Assert.Empty(host.Requests);

        using var configured = await host.GetAsync("/v1/models", Key("nearai"), Key("noiz"), Key("nousresearch"));
        var models = (await Body(configured))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(7, models.Keys.Count(id => id.StartsWith("nousresearch/", StringComparison.Ordinal)));
        Assert.Equal(128000, (int?)models["nousresearch/Hermes-4.3-36B"]!["context_window"]);
        Assert.Equal(12345, (int?)models["nearai/vendor/chat"]!["context_window"]);
        Assert.Equal(0.0000025m, (decimal?)models["nearai/vendor/chat"]!["pricing"]!["input"]);
        Assert.Equal("image", (string?)models["nearai/vendor/flux"]!["type"]);
        Assert.Equal("transcription", (string?)models["nearai/vendor/whisper"]!["type"]);
        Assert.Equal("reranking", (string?)models["nearai/vendor/reranker"]!["type"]);
        Assert.Equal("embedding", (string?)models["nearai/vendor/embed"]!["type"]);
        Assert.Equal("speech", (string?)models["noiz/text-to-sound"]!["type"]);
        Assert.Equal("transcription", (string?)models["noiz/speech-to-text"]!["type"]);
        var custom = models["noiz/text-to-speech/custom-a"]!;
        Assert.Equal("text-to-speech Custom A (custom)", (string?)custom["name"]);
        Assert.Equal("voice", (string?)Assert.Single(custom["tags"]!.AsArray()));
        Assert.Contains("noiz/text-to-speech/custom-b", models.Keys);
        Assert.Contains("noiz/text-to-speech/public-a", models.Keys);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal(request.Host == Near ? "Bearer nearai-fixture" : "noiz-fixture", request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("nousresearch", Nous, Chat, false)]
    [InlineData("nousresearch", Nous, Responses, true)]
    [InlineData("nousresearch", Nous, Messages, false)]
    [InlineData("nousresearch", Nous, Vercel, true)]
    [InlineData("nearai", Near, Chat, true)]
    [InlineData("nearai", Near, Responses, false)]
    [InlineData("nearai", Near, Messages, true)]
    [InlineData("nearai", Near, Vercel, true)]
    public async Task Text_bridges_use_native_chat_and_keep_provider_data(string provider, string upstreamHost, string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var request = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var options = new JsonObject { ["native_extension"] = JsonNode.Parse(Future), ["MODEL"] = "wrong", ["stream"] = !stream, ["Authorization"] = "wrong" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains("future_response", result);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstreamHost, sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Null(sent.Body["MODEL"]);
        Assert.Null(sent.Body["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["native_extension"]));
    }

    [Fact]
    public async Task Near_ai_images_inline_public_delivery_and_emit_completed_edit_events()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json($$"""
                {"created":42,"data":[{"url":"https://cdn.example.com/art.png?signature=private","revised_prompt":"revised","diagnostics":{{Future}}}],"api_key":"nearai-fixture"}
                """),
            "/v1/images/edits" => FixtureHost.Json($$"""{"created":43,"data":[{"b64_json":"AQID"}],"diagnostics":{{Future}}}"""),
            "/art.png?signature=private" => Binary("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var generated = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"nearai/vendor/flux","prompt":"draw","size":"512x512","nearai":{"model":"wrong","response_format":"url","native":{{Future}} } }
            """, Key("nearai"));
        var image = await Body(generated);
        Assert.Equal("AQID", (string?)image["data"]![0]!["b64_json"]);
        Assert.Equal("revised", (string?)image["data"]![0]!["revised_prompt"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), image["providerMetadata"]!["nearai"]!["data"]![0]!["diagnostics"]));
        Assert.DoesNotContain("signature=", image.ToJsonString());
        Assert.DoesNotContain("nearai-fixture", image.ToJsonString());
        var create = Assert.Single(host.Requests, request => request.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)create.Body!["response_format"]);
        Assert.Equal("vendor/flux", (string?)create.Body["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), create.Body["native"]));
        Assert.False(Assert.Single(host.Requests, request => request.Host == "cdn.example.com").Headers.ContainsKey("Authorization"));

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "upload.png");
        form.Add(new StringContent("nearai/vendor/flux"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent(Future), "native");
        using var edited = await PostForm(host, "/v1/images/edits", form, Key("nearai"));
        var events = await GatewayTests.Success(edited);
        Assert.Contains("image_edit.completed", events);
        Assert.Contains("9007199254740993", events);
        Assert.Contains("AQID", events);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits");
        Assert.Equal("Bearer nearai-fixture", sent.Headers["Authorization"]);
        Assert.Contains("upload.png", sent.RawBody);
        Assert.Contains(Future, sent.RawBody);
    }

    [Fact]
    public async Task Near_ai_reranking_respects_request_fields_and_keeps_safe_raw_response()
    {
        await using var host = await Start(request => request.Path == "/v1/rerank"
            ? FixtureHost.Json($$"""{"id":"run","model":"vendor/reranker","results":[{"index":1,"relevance_score":0.8}],"trace":{{Future}},"api_key":"nearai-fixture"}""")
            : throw new InvalidOperationException(request.Path));
        using var response = await host.PostAsync("/api/rerank", $$"""
            {"model":"nearai/vendor/reranker","query":"needle","topN":1,"documents":{"type":"text","values":["one","two"]},
             "providerOptions":{"nearai":{"top_n":10,"QUERY":"wrong","native":{{Future}} } } }
            """, Key("nearai"));
        var ranked = await Body(response);
        Assert.Equal(1, (int?)Assert.Single(ranked["ranking"]!.AsArray())!["index"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), ranked["providerMetadata"]!["nearai"]!["trace"]));
        Assert.DoesNotContain("nearai-fixture", ranked.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("needle", (string?)sent.Body!["query"]);
        Assert.Null(sent.Body["QUERY"]);
        Assert.Equal(1, (int?)sent.Body["top_n"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), sent.Body["native"]));
    }

    [Fact]
    public async Task Near_ai_embeddings_use_the_native_embeddings_endpoint()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","index":0,"embedding":[0.25,0.5]}],
             "usage":{"prompt_tokens":2,"total_tokens":2}}
            """));
        using var response = await host.PostAsync("/api/embeddings", """
            {"model":"nearai/vendor/embed","values":["hello"]}
            """, Key("nearai"));
        var body = await Body(response);
        Assert.Equal("[[0.25,0.5]]", body["embeddings"]!.ToJsonString());
        Assert.Equal(2, (int?)body["usage"]!["tokens"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((Near, "/v1/embeddings", "Bearer nearai-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
        Assert.Equal("[\"hello\"]", sent.Body["input"]!.ToJsonString());
    }

    [Fact]
    public async Task Noiz_speech_selects_voice_and_keeps_guest_calls_keyless_and_sound_cleanup_scoped()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/text-to-speech" or "/v1/guest/text-to-speech" => Binary("audio/wav"),
            "/v1/text-to-sound" => Binary("audio/mpeg", "sound-42"),
            "/v1/text-to-sound-history/sound-42" => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/speech", $$"""
            {"model":"noiz/text-to-speech/custom-a","text":"say this","voice":"other","language":"en",
             "providerOptions":{"noiz":{"text":"wrong text","voice_id":"wrong voice","authorization":"wrong","future":{{Future}} } } }
            """, Key("noiz"));
        Assert.Equal("AQID", (string?)(await Body(speech))["audio"]!["base64"]);
        using var guest = await host.PostAsync("/v1/audio/speech", """
            {"model":"noiz/guest-text-to-speech","input":"guest hello","voice":"95814add","stream_format":"sse",
             "noiz":{"target_lang":"en","filter_type":"radio","Authorization":"wrong"}}
            """, Key("noiz"));
        Assert.Contains("speech.audio.done", await GatewayTests.Success(guest));
        using var sound = await host.PostAsync("/api/speech", """
            {"model":"noiz/text-to-sound","text":"soft rain","providerOptions":{"noiz":{"duration":2}}}
            """, Key("noiz"));
        Assert.Equal("sound-42", (string?)(await Body(sound))["providerMetadata"]!["noiz"]!["generation_id"]);
        Assert.Collection(host.Requests, tts =>
        {
            Assert.Equal("noiz-fixture", tts.Headers["Authorization"]);
            Assert.Contains("custom-a", tts.RawBody);
            Assert.DoesNotContain("wrong", tts.RawBody);
            Assert.Contains(Future, tts.RawBody);
            Assert.Contains("name=target_lang\r\n\r\nen\r\n", tts.RawBody);
        }, free =>
        {
            Assert.False(free.Headers.ContainsKey("Authorization"));
            Assert.Contains("name=target_lang\r\n\r\nen\r\n", free.RawBody);
            Assert.Contains("name=filter_type\r\n\r\nradio\r\n", free.RawBody);
        }, generated =>
        {
            Assert.Contains("soft rain", generated.RawBody);
            Assert.Contains("name=duration\r\n\r\n2\r\n", generated.RawBody);
        }, deleted =>
        {
            Assert.Equal("DELETE", deleted.Method);
            Assert.Equal("noiz-fixture", deleted.Headers["Authorization"]);
        });
    }

    [Theory]
    [InlineData("nearai", "vendor/whisper", Near, "/v1/audio/transcriptions", "Bearer nearai-fixture")]
    [InlineData("noiz", "speech-to-text", Noiz, "/v1/speech-to-text", "noiz-fixture")]
    public async Task Transcriptions_preserve_segments_options_and_batch_streams(string provider, string model, string origin, string path, string authorization)
    {
        await using var host = await Start(request => request.Host == Near
            ? FixtureHost.Json($$"""{"text":"hello there","language":"en","duration":1.5,"segments":[{"text":"hello there","start":0,"end":1.5}],"trace":{{Future}}}""")
            : FixtureHost.Json($$"""{"code":0,"data":{"transcript":"hello there","language":"en","duration":1.5,"segments":[{"text":"hello there","start":0,"end":1.5}],"trace":{{Future}} } }"""));
        using var sdk = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"{{provider}}/{{model}}","audio":"AQID","mediaType":"audio/wav","providerOptions":{"{{provider}}":{"language":"en","file":"wrong","native":{{Future}} } } }
            """, Key(provider));
        var transcript = await Body(sdk);
        Assert.Equal("hello there", (string?)transcript["text"]);
        Assert.Equal(1.5, (double?)transcript["segments"]![0]!["endSecond"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Future), transcript["providerMetadata"]![provider]!["trace"]));

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        form.Add(new StringContent($"{provider}/{model}"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$"""{"native":{{Future}}}"""), provider);
        using var native = await PostForm(host, "/v1/audio/transcriptions", form, Key(provider));
        var events = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
        Assert.Contains("hello there", events);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal(origin, request.Host);
            Assert.Equal(path, request.Path);
            Assert.Equal(authorization, request.Headers["Authorization"]);
            Assert.Contains(Future, request.RawBody);
            Assert.DoesNotContain("wrong", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
        });
    }

    [Fact]
    public async Task Invalid_guest_and_reranking_inputs_fail_before_contacting_upstream()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var guest = await host.PostAsync("/api/speech", """
            {"model":"noiz/guest-text-to-speech","text":"hi","language":"ja","voice":"95814add"}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, guest.StatusCode);
        using var sound = await host.PostAsync("/api/speech", """
            {"model":"noiz/text-to-sound","text":"hi","providerOptions":{"noiz":{"duration":31}}}
            """, Key("noiz"));
        Assert.Equal(HttpStatusCode.BadRequest, sound.StatusCode);
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"nearai/vendor/rerank","query":"needle","documents":{"type":"text","values":[2]}}
            """, Key("nearai"));
        Assert.Equal(HttpStatusCode.BadRequest, rank.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime, string? generation = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        if (generation is not null) response.Headers.Add("X-Gen-Product-Id", generation);
        return response;
    }
    private static async Task<HttpResponseMessage> PostForm(FixtureHost host, string path, MultipartFormDataContent form, (string Name, string Value) key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
        request.Headers.Add(key.Name, key.Value);
        return await host.Client.SendAsync(request);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool allowGuestListing = false)
        => FixtureHost.StartAsync(reply, configure: services => services.AddNousResearch().AddNEARAI().AddNoiz(),
            configureHost: host => host.Configuration["Providers:noiz:AllowKeylessModelListing"] = allowGuestListing.ToString(),
            additionalHttpClients: ["nousresearch", "nearai", "nearai-assets", "noiz"]);
}
