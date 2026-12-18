using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Impossibl;
using Streaik.Providers.MiroMind;
using Streaik.Providers.RedPill;

namespace Streaik.Gateway.Tests;

public sealed class MiroMindRedPillImpossiblTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Images = "/v1/images/generations", Speech = "/v1/audio/speech", Transcriptions = "/v1/audio/transcriptions";
    private static readonly (string Name, string Value) ImpossiblKey = Key("impossibl"), RedPillKey = Key("redpill");

    [Fact]
    public async Task Discovery_preserves_names_limits_prices_and_nested_native_ids()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.miromind.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","context_length":8192,"max_completion_tokens":4096}]}"""),
            "api.redpill.ai" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","name":"Red Chat","context_length":4096,"pricing":{"prompt":"1e-6","completion":"0.000002"}},
                         {"id":"recraft/recraft-v3"}]}
                """),
            "api.impossibl.com" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","owned_by":"vendor","display_name":"Impossibl Chat","context_window":16000,
                          "pricing":{"input_per_mtok_usd":2,"output_per_mtok_usd":4,"cached_input_per_mtok_usd":0.5}}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("miromind"), RedPillKey, ImpossiblKey);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        var miro = models["miromind/vendor/Model"]!;
        Assert.Equal(8192, (int?)miro["context_window"]);
        Assert.Equal(4096, (int?)miro["max_tokens"]);
        var red = models["redpill/vendor/Model"]!;
        Assert.Equal("Red Chat", (string?)red["name"]);
        Assert.Equal(0.000001m, Price(red, "input"));
        Assert.Equal(0.000002m, Price(red, "output"));
        Assert.Equal("image", (string?)models["redpill/recraft/recraft-v3"]!["type"]);
        Assert.Equal("image", (string?)models["redpill/stability/stable-diffusion-ultra"]!["type"]);
        var impossibl = models["impossibl/vendor/Model"]!;
        Assert.Equal("Impossibl Chat", (string?)impossibl["name"]);
        Assert.Equal(16000, (int?)impossibl["context_window"]);
        Assert.Equal(0.000002m, Price(impossibl, "input"));
        Assert.Equal(0.000004m, Price(impossibl, "output"));
        Assert.Equal(0.0000005m, Price(impossibl, "input_cache_read"));
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal("/v1/models", request.Path));
    }

    [Theory]
    [InlineData("miromind", Chat, Chat, false)]
    [InlineData("miromind", Responses, Responses, false)]
    [InlineData("miromind", Responses, Responses, true)]
    [InlineData("miromind", Messages, Chat, true)]
    [InlineData("miromind", Vercel, Chat, true)]
    [InlineData("redpill", Chat, Chat, false)]
    [InlineData("redpill", Chat, Chat, true)]
    [InlineData("redpill", Responses, Chat, false)]
    [InlineData("redpill", Responses, Chat, true)]
    [InlineData("redpill", Messages, Chat, false)]
    [InlineData("redpill", Vercel, Chat, true)]
    [InlineData("impossibl", Chat, Chat, true)]
    [InlineData("impossibl", Responses, Responses, false)]
    [InlineData("impossibl", Messages, Messages, false)]
    [InlineData("impossibl", Messages, Messages, true)]
    [InlineData("impossibl", Vercel, Chat, true)]
    public async Task Text_routes_keep_native_options_and_gateway_owned_fields(string provider, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = Turn(ingress, $"{provider}/vendor/Model", stream);
        var scoped = new JsonObject { [provider] = JsonNode.Parse("""
            {"trace":{"values":[1,null,{"enabled":false}]},"model":"ignored","messages":[],"stream":false,"authorization":"fake"}
            """) };
        body[ingress == Responses ? "providerOptions" : "providerMetadata"] = scoped;
        var credential = Key(provider);
        using var response = await host.PostAsync(ingress, body.ToJsonString(), credential, ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress == upstream && (ingress != Messages || !stream)) Assert.Contains("future_response", wire);
        var observed = Assert.Single(host.Requests);
        Assert.Equal(upstream, observed.Path);
        Assert.Equal(stream, observed.Stream);
        Assert.Equal($"Bearer {credential.Value}", observed.Headers["Authorization"]);
        Assert.False(observed.Headers.ContainsKey(credential.Name));
        Assert.Equal("vendor/Model", (string?)observed.Body!["model"]);
        Assert.Equal(stream, (bool?)observed.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(scoped[provider]!["trace"], observed.Body["trace"]));
        Assert.Null(observed.Body["providerMetadata"]);
        Assert.Null(observed.Body["providerOptions"]);
        Assert.Null(observed.Body["authorization"]);
        if (upstream == Messages)
        {
            Assert.Equal("2023-06-01", observed.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", observed.Headers["anthropic-beta"]);
        }
    }

    [Theory]
    [InlineData("redpill", "recraft/recraft-v3")]
    [InlineData("impossibl", "vendor/image")]
    public async Task Images_inline_url_fallback_preserve_native_diagnostics_and_do_not_leak_auth(string provider, string model)
    {
        await using var host = await Start(request => request.Host == "media.example.com"
            ? Binary("image/png") : FixtureHost.Json("""
              {"data":[{"url":"https://media.example.com/out.png?sig=delivery-token","vendor_image":{"seed":42}}],"trace":{"stages":[1,null]}}
              """));
        var key = Key(provider);
        using var inline = await host.PostAsync("/api/images", $$"""
            {"model":"{{provider}}/{{model}}","prompt":"draw","size":"1024x1024","seed":3,
             "providerOptions":{"{{provider}}":{"trace":{"flags":[false,null]},"model":"ignore","authorization":"fake"} } }
            """, key);
        var result = await Json(inline);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Contains("seed", result["warnings"]!.ToJsonString());
        Assert.Equal(42, (int?)result["providerMetadata"]![provider]!["data"]![0]!["vendor_image"]!["seed"]);
        Assert.DoesNotContain("delivery-token", result.ToJsonString());
        var sent = host.Requests.First();
        Assert.Equal(Images, sent.Path);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal("b64_json", (string?)sent.Body["response_format"]);
        Assert.False((bool?)sent.Body["trace"]!["flags"]![0]);
        Assert.Null(sent.Body["seed"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.DoesNotContain(host.Requests.Last().Headers, pair => pair.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || pair.Key.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));

        using var url = await host.PostAsync(Images, $$"""{"model":"{{provider}}/{{model}}","prompt":"draw","response_format":"url"}""", key);
        Assert.Contains("https://media.example.com/out.png", (await Json(url))["data"]![0]!["url"]!.ToString());
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal("url", (string?)host.Requests.Last().Body!["response_format"]);

        using var sse = await host.PostAsync(Images, $$"""{"model":"{{provider}}/{{model}}","prompt":"draw","stream":true}""", key);
        var events = await GatewayTests.Success(sse);
        Assert.Contains("image_generation.completed", events);
        Assert.Contains("AQID", events);
        Assert.Contains("vendor_image", events);
        Assert.Null(host.Requests.ElementAt(3).Body!["stream"]);

        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"{{provider}}/{{model}}","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Equal(5, host.Requests.Count);
    }

    [Fact]
    public async Task Impossibl_embeddings_and_speech_forward_provider_native_options()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""
                {"object":"list","model":"vendor/embed","data":[{"object":"embedding","embedding":[0.25,0.5],"index":0}],
                 "usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"model_revision":[1,null]}}
                """),
            Speech => Binary("audio/wav"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embed = await host.PostAsync("/api/embeddings", """
            {"model":"impossibl/vendor/embed","values":["text"],"providerOptions":{"impossibl":{"input":"ignored","trace":{"level":2}}}}
            """, ImpossiblKey);
        var embeddings = await Json(embed);
        Assert.Equal(1, (int?)embeddings["response"]!["body"]!["trace"]!["model_revision"]![0]);
        Assert.Equal("text", (string?)host.Requests.First().Body!["input"]![0]);
        Assert.Equal(2, (int?)host.Requests.First().Body!["trace"]!["level"]);

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"impossibl/vendor/tts","text":"hi","voice":"v","outputFormat":"wav",
             "providerOptions":{"impossibl":{"native":{"values":[1,null]}}}}
            """, ImpossiblKey);
        Assert.Equal("AQID", (string?)(await Json(speech))["audio"]!["base64"]);
        Assert.Equal(1, (int?)host.Requests.Last().Body!["native"]!["values"]![0]);
        Assert.Equal("wav", (string?)host.Requests.Last().Body!["response_format"]);

        using var stream = await host.PostAsync(Speech, """
            {"model":"impossibl/vendor/tts","input":"hi","voice":"v","stream_format":"sse",
             "providerMetadata":{"impossibl":{"native":{"enabled":true},"input":"ignored"}}}
            """, ImpossiblKey);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", events);
        Assert.Contains("AQID", events);
        Assert.Contains("speech.audio.done", events);
        Assert.Equal("hi", (string?)host.Requests.Last().Body!["input"]);
        Assert.True((bool?)host.Requests.Last().Body!["native"]!["enabled"]);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);
    }

    [Fact]
    public async Task Impossibl_transcriptions_preserve_multipart_options_and_native_stream_frames()
    {
        await using var host = await Start(request => Field(request, "stream")
            ? FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello","trace":[true,null]}""",
                """{"type":"transcript.text.done","text":"hello","languages":[{"code":"nl"}],"trace":{"done":true}}""")
            : FixtureHost.Json("""{"text":"hello","languages":[{"code":"nl"}],"trace":{"stages":[1,null]}}"""));
        using var batch = await host.PostAsync("/api/transcriptions", """
            {"model":"impossibl/vendor/stt","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"impossibl":{"model":"ignore","keywords":["term-a","term-b"],"native":{"value":true}}}}
            """, ImpossiblKey);
        var result = await Json(batch);
        Assert.Equal("nl", (string?)result["language"]);
        Assert.Equal(1, (int?)result["providerMetadata"]!["impossibl"]!["trace"]!["stages"]![0]);
        var form = host.Requests.First();
        Assert.Equal(Transcriptions, form.Path);
        Assert.True(Field(form, "keywords[]"));
        Assert.Contains("term-a", form.RawBody);
        Assert.Contains("term-b", form.RawBody);
        Assert.Contains("vendor/stt", form.RawBody);
        Assert.Contains("{\"value\":true}", form.RawBody);
        Assert.DoesNotContain("ignore", form.RawBody);

        using var stream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"impossibl/vendor/stt","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,
             "providerOptions":{"impossibl":{"languages":["nl"]}}}
            """, ImpossiblKey);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("hello", events);
        Assert.Contains("\"trace\":[true,null]", events);
        Assert.Contains("\"trace\":{\"done\":true}", events);
        Assert.True(Field(host.Requests.Last(), "languages[]"));

        using var nativeForm = new MultipartFormDataContent();
        nativeForm.Add(new StringContent("impossibl/vendor/stt"), "model");
        nativeForm.Add(new StringContent("true"), "stream");
        nativeForm.Add(new StringContent("""{"impossibl":{"keywords":["native-term"]}}"""), "providerMetadata");
        nativeForm.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "sample.wav");
        using var native = await host.PostFormAsync(Transcriptions, nativeForm, ImpossiblKey);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
        Assert.True(Field(host.Requests.Last(), "keywords[]"));
        Assert.Contains("native-term", host.Requests.Last().RawBody);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddMiroMind().AddRedPill().AddImpossibl(),
            additionalHttpClients: ["miromind", "redpill", "redpill-assets", "impossibl", "impossibl-assets"]);

    private static (string Name, string Value) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    private static decimal Price(JsonNode model, string field)
        => decimal.Parse(model["pricing"]![field]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);

    private static bool Field(FixtureHost.UpstreamRequest request, string field)
        => request.RawBody?.Replace("\"", "", StringComparison.Ordinal).Contains($"name={field}\r\n", StringComparison.Ordinal) == true;

    private static HttpResponseMessage Binary(string mediaType)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mediaType) } } };

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        request["model"] = model;
        if (route != Vercel) request["stream"] = stream;
        return request;
    }
}
