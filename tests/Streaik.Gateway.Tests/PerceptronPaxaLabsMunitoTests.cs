using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Munito;
using Streaik.Providers.PaxaLabs;
using Streaik.Providers.Perceptron;

namespace Streaik.Gateway.Tests;

public sealed class PerceptronPaxaLabsMunitoTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Pdf = "data:application/pdf;base64,AQID";
    private static readonly (string, string) Perceptron = ("X-Perceptron-Key", "test-perceptron"),
        Paxa = ("X-PaxaLabs-Key", "test-paxa"), Munito = ("X-Munito-Key", "test-munito");

    [Fact]
    public async Task Discovery_preserves_namespaces_and_lists_media_aliases_and_special_models()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.paxalabs.com" => FixtureHost.Json("""{"models":[{"id":"paxa-tts-flash-v1","name":"Flash","product":"tts","voices":["nida"]},{"id":"paxa-ocr-lite-v1","product":"ocr"}]}"""),
            "api.munito.ai" => FixtureHost.Json("""{"data":[{"id":"google/gemma-4-12b"},{"id":"vendor/version","owned_by":"vendor"}]}"""),
            _ => FixtureHost.Json("""{"data":[{"id":"vision/V1","owned_by":"perceptron"}]}""")
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Perceptron, Paxa, Munito);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!);
        Assert.Contains("perceptron/vision/V1", models.Keys);
        Assert.Equal("speech", (string?)models["paxalabs/paxa-tts-flash-v1/nida"]!["type"]);
        Assert.Equal("transcription", (string?)models["munito/google/gemma-4-12b"]!["type"]);
        Assert.Equal("decision", (string?)models["munito/blockbrain/cygnet"]!["type"]);
        Assert.Contains("munito/munito/ocr-auto", models.Keys);
        Assert.All(host.Requests, request =>
        {
            if (request.Host == "api.paxalabs.com") Assert.False(request.Headers.ContainsKey("Authorization"));
            else Assert.Equal("Bearer " + (request.Host == "api.munito.ai" ? Munito.Item2 : Perceptron.Item2), request.Headers["Authorization"]);
        });
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Perceptron_vision_and_native_extensions_survive_protocol_bridges(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.perceptron.inc", Chat), (request.Host, request.Path));
            Assert.Equal("Bearer " + Perceptron.Item2, request.Headers["Authorization"]);
            Assert.Equal("vision/V1", (string?)request.Body!["model"]);
            Assert.Equal(stream, (bool?)request.Body["stream"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["messages"]![0]!["content"]![0]!["image_url"]!["url"]);
            Assert.Equal("[0,null,false]", request.Body["vision_hint"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body["providerOptions"]);
            return FixtureHost.Reply(request);
        });
        var body = Body(route, "perceptron/vision/V1", stream, image: true);
        var options = JsonNode.Parse("""{"perceptron":{"vision_hint":[0,null,false],"model":"other","authorization":"other","stream":false}}""");
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Perceptron, Munito);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Vercel, true)]
    public async Task Munito_uses_native_protocols_with_passthrough(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            var native = route == Vercel ? Responses : route;
            Assert.Equal(("api.munito.ai", "/inference" + native), (request.Host, request.Path));
            Assert.Equal("Bearer " + Munito.Item2, request.Headers["Authorization"]);
            Assert.Equal("vendor/model", (string?)request.Body!["model"]);
            Assert.Equal("[0,null,false]", request.Body["future_options"]!["nested"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            if (route == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            return FixtureHost.Reply(request with { Path = native });
        });
        var body = Body(route, "munito/vendor/model", stream);
        body[route is Vercel or Messages ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"munito":{"future_options":{"nested":[0,null,false]},"model":"other","api_key":"other"}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Munito, Perceptron);
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Paxa_translation_preserves_batched_segments_and_raw_result()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.paxalabs.com", "/v1/translate"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Paxa.Item2, request.Headers["Authorization"]);
            Assert.Equal("[\"first\",\"second\"]", request.Body!["text"]!.ToJsonString());
            Assert.Equal("auto", (string?)request.Body["source"]);
            Assert.Equal("th", (string?)request.Body["target"]);
            Assert.Equal("[null,false]", request.Body["future"]!.ToJsonString());
            return FixtureHost.Json("""{"translations":[{"text":"one","alternatives":["alternative"]},{"text":"two"}],"usage":{"credits":5}}""");
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"paxalabs/paxa-translation-lite-v1","input":[{"role":"user","content":[{"type":"input_text","text":"first"},{"type":"input_text","text":"second"}]}],
             "providerOptions":{"paxalabs":{"future":[null,false],"text":"override"}}}
            """, Paxa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("one", wire);
        Assert.Contains("two", wire);
        Assert.Contains("alternative", wire);
        Assert.Contains("credits", wire);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    [InlineData(Vercel)]
    public async Task Paxa_OCR_preserves_structured_pages_and_inline_files(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.paxalabs.com", "/v1/ocr"), (request.Host, request.Path));
            Assert.Equal("AQID", (string?)request.Body!["document"]);
            Assert.Equal("structured", (string?)request.Body["output"]);
            return FixtureHost.Json("""{"pages":[{"page":0,"blocks":[{"text":"recognized page"}]}],"usage":{"pages":1},"vendor":{"x":false}}""");
        });
        var body = Document(route, "paxalabs/paxa-ocr-lite-v1");
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"paxalabs":{"output":"structured","document":"override"}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Paxa);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("recognized page", wire);
        Assert.Contains("vendor", wire);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paxa_speech_routes_voice_alias_and_streams_native_binary(bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.paxalabs.com", "/v1/audio/speech"), (request.Host, request.Path));
            Assert.Equal("nida", (string?)request.Body!["voice"]);
            Assert.Equal("paxa-tts-flash-v1", (string?)request.Body["model"]);
            Assert.Equal(stream, (bool?)request.Body["stream"]);
            Assert.Equal("[null,0]", request.Body["native"]!.ToJsonString());
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        var format = stream ? "sse" : "audio";
        using var response = await host.PostAsync("/v1/audio/speech", $$$$"""
            {"model":"paxalabs/paxa-tts-flash-v1/nida","input":"test","response_format":"wav","stream_format":"{{{{format}}}}","providerOptions":{"paxalabs":{"native":[null,0],"voice":"override"}}}
            """, Paxa);
        if (stream) Assert.Contains("speech.audio.done", await GatewayTests.Success(response));
        else { Assert.True(response.IsSuccessStatusCode); Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType); Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync()); }
    }

    [Fact]
    public async Task Paxa_Vercel_speech_accepts_native_voice_and_speed_for_the_base_model()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("nida", (string?)request.Body!["voice"]);
            Assert.Equal(1.2, (double?)request.Body["speed"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        var body = Body(Vercel, "paxalabs/paxa-tts-flash-v1", true);
        body["providerMetadata"] = JsonNode.Parse("""{"paxalabs":{"voice":"nida","speed":1.2}}""");
        using var response = await host.PostAsync(Vercel, body.ToJsonString(), Paxa);
        Assert.Contains("data:audio/mpeg;base64,AQID", await GatewayTests.Success(response));
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Munito_OCR_polls_in_selected_region_and_keeps_raw_results(string route)
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/inference/v1/ocr/job")
                return FixtureHost.Json("""{"status":"completed","pages":[{"markdown":"# OCR heading","images":[{"id":"test.png","base64":"AQID"}]}],"future":[null,1]}""");
            if (request.Path == "/inference/v1/models") return FixtureHost.Json("""{"data":[]}""");
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new("/inference/v1/ocr/job", UriKind.Relative);
            return accepted;
        });
        var body = Document(route, "munito/munito/ocr-auto");
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"munito":{"region":"eu","async":true,"service_tier":"flex"}}""");
        if (route == Vercel) body["messages"]!.AsArray().Insert(0, JsonNode.Parse("""
            {"id":"earlier","role":"assistant","parts":[{"type":"dynamic-tool","toolName":"munito_ocr","toolCallId":"munito-ocr-earlier",
              "state":"output-available","providerExecuted":true,"input":{},"output":{"structuredContent":{"previous":true}}}]}
            """));
        using var response = await host.PostAsync(route, body.ToJsonString(), Munito);
        Assert.Collection(host.Requests.Where(request => request.Path != "/inference/v1/models"), submitted =>
        {
            Assert.Equal(("POST", "api.eu.munito.ai", "/inference/v1/ocr"), (submitted.Method, submitted.Host, submitted.Path));
            Assert.Equal("Bearer " + Munito.Item2, submitted.Headers["Authorization"]);
            Assert.Equal("respond-async", submitted.Headers.GetValueOrDefault("Prefer"));
            Assert.Equal("flex", submitted.Headers.GetValueOrDefault("munito-service-tier"));
            Assert.Equal("AQID", (string?)submitted.Body!["document"]!["data"]);
            Assert.Null(submitted.Body["model"]);
            Assert.Null(submitted.Body["region"]);
        }, polled =>
        {
            Assert.Equal(("GET", "api.eu.munito.ai", "/inference/v1/ocr/job"), (polled.Method, polled.Host, polled.Path));
            Assert.Equal("Bearer " + Munito.Item2, polled.Headers["Authorization"]);
        });
        var wire = await GatewayTests.Success(response);
        Assert.Contains("OCR heading", wire);
        Assert.Contains("future", wire);
        if (route == Vercel) { Assert.Contains("tool-output-available", wire); Assert.Contains("structuredContent", wire); }
    }

    [Fact]
    public async Task Munito_OCR_never_forwards_auth_to_a_different_polling_origin()
    {
        await using var host = await Start(_ =>
        {
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new("https://api.eu.munito.ai/inference/v1/ocr/job");
            return accepted;
        });
        using var response = await host.PostAsync(Chat, Document(Chat, "munito/munito/ocr-auto").ToJsonString(), Munito);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Munito_transcription_native_text_and_batch_event_framing_use_multipart()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.eu.munito.ai", "/inference/v1/audio/transcriptions"), (request.Host, request.Path));
            Assert.Contains("google/gemma-4-12b", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            Assert.DoesNotContain("name=region", request.RawBody);
            return new(HttpStatusCode.OK) { Content = new StringContent("transcribed", System.Text.Encoding.UTF8, "text/plain") };
        });
        foreach (var stream in new[] { "false", "true" })
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(file, "file", "clip.wav");
            form.Add(new StringContent("munito/google/gemma-4-12b"), "model");
            form.Add(new StringContent("text"), "response_format");
            form.Add(new StringContent("eu"), "region");
            form.Add(new StringContent(stream), "stream");
            using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Munito);
            var wire = await GatewayTests.Success(response);
            Assert.Contains("transcribed", wire);
            if (stream == "true") Assert.Contains("transcript.text.done", wire);
        }
    }

    [Fact]
    public async Task Munito_decisions_prefer_the_native_endpoint_for_each_contract()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + Munito.Item2, request.Headers["Authorization"]);
            if (request.Path == "/inference/v1/systemone")
            {
                Assert.Equal("api.eu.munito.ai", request.Host);
                Assert.Equal("noul", (string?)request.Body!["questions"]!["check"]!["type"]);
                return FixtureHost.Json("""{"answers":{"check":{"type":"noul","noul":0.72}},"usage":{"input_tokens":3},"future":{"arity":[null,2]}}""");
            }
            Assert.Equal("/inference/v1/decisions", request.Path);
            Assert.Equal("predicate", (string?)request.Body!["questions"]![0]!["type"]);
            return FixtureHost.Json("""{"model":"blockbrain/cygnet","answers":[{"type":"predicate","probability":0.72}],"usage":{"input_tokens":3,"output_tokens":0,"total_tokens":3},"future":{"arity":[null,2]}}""");
        });
        using var vercel = await host.PostAsync("/api/decisions", """
            {"model":"munito/blockbrain/cygnet","state":[{"type":"text","text":"evidence"}],"questions":{"check":{"type":"boolean","instructions":"check"}},"providerOptions":{"munito":{"region":"eu"}}}
            """, Munito);
        Assert.Contains("future", await GatewayTests.Success(vercel));
        using var openai = await host.PostAsync("/v1/decisions", """
            {"model":"munito/blockbrain/cygnet","input":"evidence","questions":[{"type":"predicate","instructions":"check"}]}
            """, Munito);
        Assert.Contains("future", await GatewayTests.Success(openai));
    }

    private static JsonObject Document(string route, string model)
        => WithModel(route, model, route switch
        {
            Chat => $$$"""{"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{Pdf}}}"}}]}]}""",
            Responses => $$"""{"input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","file_data":"{{Pdf}}"}]}]}""",
            Messages => """{"max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","title":"one.pdf","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}]}""",
            _ => $$"""{"messages":[{"id":"latest","role":"user","parts":[{"type":"file","filename":"one.pdf","mediaType":"application/pdf","url":"{{Pdf}}"}]}]}"""
        });

    private static JsonObject Body(string route, string model, bool stream, bool image = false)
        => WithModel(route, model, (route, image) switch
        {
            (Chat, true) => """{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}""",
            (Responses, true) => """{"input":[{"role":"user","content":[{"type":"input_image","image_url":"data:image/png;base64,AQID"}]}]}""",
            (Messages, true) => """{"max_tokens":100,"messages":[{"role":"user","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"AQID"}}]}]}""",
            (Vercel, true) => """{"messages":[{"id":"latest","role":"user","parts":[{"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}]}""",
            (Responses, _) => """{"input":"test"}""",
            (Vercel, _) => """{"messages":[{"id":"latest","role":"user","parts":[{"type":"text","text":"test"}]}]}""",
            _ => """{"max_tokens":100,"messages":[{"role":"user","content":"test"}]}"""
        }, stream);

    private static JsonObject WithModel(string route, string model, string json, bool stream = false)
    {
        var body = JsonNode.Parse(json)!.AsObject();
        body["model"] = model;
        if (route != Vercel) body["stream"] = stream;
        return body;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddPerceptron().AddPaxaLabs().AddMunito(),
            additionalHttpClients: ["perceptron", "paxalabs", "munito"]);
}
