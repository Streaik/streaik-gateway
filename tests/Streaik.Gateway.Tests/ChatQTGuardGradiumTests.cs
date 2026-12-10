using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class ChatQTGuardGradiumTests
{
    private const string Chat = "/v1/chat/completions";
    private static readonly (string, string) ChatQT = ("X-ChatQT-Key", "chatqt-fixture");
    private static readonly (string, string) Guard = ("X-PredictionGuard-Key", "guard-fixture");
    private static readonly (string, string) Gradium = ("X-Gradium-Key", "gradium-fixture");

    [Fact]
    public async Task Catalog_discovers_chat_pricing_capabilities_and_speech_voices()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host switch
        {
            "api.chatqt.com" when request.Path == "/api/v1/models" && request.Headers["Authorization"] == "Bearer chatqt-fixture"
                => FixtureHost.Json("""{"data":[{"id":"vendor/model","name":"ChatQT Model","context_length":65536,"pricing":{"prompt":"0.000001","completion":0.000002}}]}"""),
            "api.predictionguard.com" when request.Path == "/models" && request.Headers["Authorization"] == "Bearer guard-fixture"
                => FixtureHost.Json("""
                    {"data":[{"id":"vendor/vision","capabilities":{"chat_with_image":true}},
                    {"id":"embed","capabilities":{"embedding":true}},{"id":"rank","capabilities":{"rerank":true}},
                    {"id":"unused","capabilities":{"chat_completion":false}}]}
                    """),
            "eu.api.gradium.ai" when request.Path == "/api/voices/?skip=0&limit=100&include_catalog=true" && request.Headers["x-api-key"] == Gradium.Item2
                => FixtureHost.Json("""{"voices":[{"uid":"ava","name":"Ava","language":"en","tags":["catalog"]}]}"""),
            _ => new(HttpStatusCode.NotFound)
        }, chatQTGuardGradium: true);
        using var response = await host.GetAsync("/v1/models", ChatQT, Guard, Gradium);
        var data = (await Json(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(65536, (int?)data["chatqt/vendor/model"]!["context_window"]);
        Assert.Equal(0.000002m, (decimal?)data["chatqt/vendor/model"]!["pricing"]!["output"]);
        Assert.Equal("language", (string?)data["predictionguard/vendor/vision"]!["type"]);
        Assert.Equal("embedding", (string?)data["predictionguard/embed"]!["type"]);
        Assert.Equal("reranking", (string?)data["predictionguard/rank"]!["type"]);
        Assert.False(data.ContainsKey("predictionguard/unused"));
        Assert.Equal("transcription", (string?)data["gradium/default"]!["type"]);
        Assert.Equal("speech", (string?)data["gradium/default/ava"]!["type"]);
        Assert.Equal("Ava (en)", (string?)data["gradium/default/ava"]!["name"]);
    }

    [Theory]
    [InlineData("chatqt", Chat, false)]
    [InlineData("chatqt", Chat, true)]
    [InlineData("predictionguard", Chat, false)]
    [InlineData("predictionguard", Chat, true)]
    [InlineData("chatqt", "/v1/responses", false)]
    [InlineData("predictionguard", "/v1/messages", true)]
    [InlineData("chatqt", "/api/chat", true)]
    public async Task Chat_uses_one_native_endpoint_across_protocols(string provider, string route, bool stream)
    {
        var chatQT = provider == "chatqt";
        var key = chatQT ? ChatQT : Guard;
        await using var host = await FixtureHost.StartAsync(request => FixtureHost.Reply(request with { Path = Chat }), chatQTGuardGradium: true);
        var payload = JsonNode.Parse(route switch
        {
            "/v1/responses" => """{"input":"hello"}""",
            "/v1/messages" => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            "/api/chat" => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        payload["model"] = $"{provider}/vendor/model";
        if (route != "/api/chat") payload["stream"] = stream;
        var options = JsonNode.Parse("""{"future_request":{"fields":[1,false,null]},"model":"incorrect","authorization":"incorrect"}""");
        if (route == "/api/chat") payload["providerMetadata"] = new JsonObject { [provider] = options };
        else payload[provider] = options;
        using var response = await host.PostAsync(route, payload.ToJsonString(), key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Chat) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(chatQT ? "api.chatqt.com" : "api.predictionguard.com", sent.Host);
        Assert.Equal(chatQT ? "/api/v1/chat/completions" : "/chat/completions", sent.Path);
        Assert.Equal("Bearer " + key.Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.False((bool?)sent.Body["future_request"]!["fields"]![1]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
    }

    [Fact]
    public async Task Guard_preserves_raw_embeddings_and_reranking_without_inventing_usage()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/embeddings" => FixtureHost.Json("""{"object":"list","model":"embed","data":[{"object":"embedding","index":0,"embedding":[0.2,0.3]}],"diagnostics":{"flags":[true]}}"""),
            "/rerank" => FixtureHost.Json("""{"results":[{"index":0,"relevance_score":0.3},{"index":1,"relevance_score":0.7}],"diagnostics":{"flags":[true]}}"""),
            _ => new(HttpStatusCode.NotFound)
        }, chatQTGuardGradium: true);
        using var embed = await host.PostAsync("/api/embeddings", """
            {"model":"predictionguard/embed","values":["text"],"providerOptions":{"predictionguard":{"native":{"nested":true},"input":"override"}}}
            """, Guard);
        var body = await Json(embed);
        Assert.Null(body["usage"]);
        Assert.True((bool?)body["response"]!["body"]!["diagnostics"]!["flags"]![0]);
        Assert.Equal(0.2, (double?)body["embeddings"]![0]![0]);
        using var openai = await host.PostAsync("/v1/embeddings", """
            {"model":"predictionguard/embed","input":"text","encoding_format":"float","predictionguard":{"native":{"nested":true}}}
            """, Guard);
        var native = await Json(openai);
        Assert.Equal("predictionguard/embed", (string?)native["model"]);
        Assert.Null(native["usage"]);
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"predictionguard/rank","query":"q","documents":{"type":"text","values":["a","b"]},"topN":1,
             "providerOptions":{"predictionguard":{"native":{"nested":true},"query":"override","top_n":42}}}
            """, Guard);
        var ranking = await Json(rank);
        Assert.Equal(1, (int?)Assert.Single(ranking["ranking"]!.AsArray())!["index"]);
        Assert.True((bool?)ranking["providerMetadata"]!["predictionguard"]!["diagnostics"]!["flags"]![0]);
        Assert.Equal("q", (string?)host.Requests.Last().Body!["query"]);
        Assert.Null(host.Requests.Last().Body!["top_n"]);
        Assert.Equal("text", (string?)host.Requests.First().Body!["input"]![0]);
        Assert.All(host.Requests, sent =>
        {
            Assert.Equal("Bearer guard-fixture", sent.Headers["Authorization"]);
            Assert.True((bool?)sent.Body!["native"]!["nested"]);
            Assert.Null(sent.Body["encoding_format"]);
        });
        using var unsupported = await host.PostAsync("/v1/embeddings", """
            {"model":"predictionguard/embed","input":"text","encoding_format":"base64"}
            """, Guard);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Fact]
    public async Task Gradium_sends_native_speech_options_and_reads_binary_and_HTTP_events()
    {
        await using var host = await FixtureHost.StartAsync(request => (bool?)request.Body?["only_audio"] == true
            ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }
            : Ndjson("""{"type":"ready"}""", """{"type":"audio","audio":"AQID","native":{"frame":1}}""", """{"type":"end_of_stream"}"""),
            chatQTGuardGradium: true);
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"gradium/default/ava","text":"hello","voice":"ignored","outputFormat":"wave",
             "providerOptions":{"gradium":{"future":{"items":[true]},"only_audio":false}}}
            """, Gradium);
        var body = await Json(speech);
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.Equal("wav", (string?)body["audio"]!["format"]);
        Assert.True((bool?)host.Requests.First().Body!["future"]!["items"]![0]);
        using var stream = await host.PostAsync("/v1/audio/speech", """
            {"model":"gradium/default/ava","input":"hello","stream_format":"sse"}
            """, Gradium);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("speech.audio.done", wire);
        Assert.False((bool?)host.Requests.Last().Body!["only_audio"]);
        Assert.All(host.Requests, sent =>
        {
            Assert.Equal("POST", sent.Method);
            Assert.Equal("/api/speech/tts", sent.Path);
            Assert.Equal(Gradium.Item2, sent.Headers["x-api-key"]);
            Assert.Equal("ava", (string?)sent.Body!["voice_id"]);
            Assert.Equal("hello", (string?)sent.Body["text"]);
        });
    }

    [Fact]
    public async Task Gradium_transcribes_raw_audio_and_retains_native_NDJSON_and_timestamps()
    {
        await using var host = await FixtureHost.StartAsync(_ => Ndjson(
            """{"type":"text","text":"hello","start_s":0.5,"native":{"items":[true]}}""", """{"type":"end_text","stop_s":1.3}"""), chatQTGuardGradium: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"gradium/default","audio":"AQID","mediaType":"audio/wav","providerOptions":{"gradium":{"language":"en","temperature":0.2,"future":{"items":[1]}}}}
            """, Gradium);
        var body = await Json(response);
        Assert.Equal("hello", (string?)body["text"]);
        Assert.Equal(0.5, (double?)body["segments"]![0]!["startSecond"]);
        Assert.True((bool?)body["providerMetadata"]!["gradium"]!["events"]![0]!["native"]!["items"]![0]);
        Assert.Equal("hello", (string?)body["response"]!["body"]![0]!["text"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("\u0001\u0002\u0003", sent.RawBody);
        Assert.Equal(Gradium.Item2, sent.Headers["x-api-key"]);
        var query = QueryHelpers.ParseQuery(sent.Path.Split('?', 2)[1]);
        Assert.Equal("default", query["model"].ToString());
        Assert.Equal("wav", query["input_format"].ToString());
        var options = JsonNode.Parse(query["json_config"].ToString())!;
        Assert.Equal(0.2, (double?)options["temp"]);
        Assert.Equal(1, (int?)options["future"]!["items"]![0]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("gradium/default"), "model");
        form.Add(new StringContent("true"), "stream");
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "audio.wav");
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", form, Gradium);
        var events = await GatewayTests.Success(streamed);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);

        using var chat = await host.PostAsync("/v1/responses", """
            {"model":"gradium/default","input":[{"role":"user","content":[{"type":"input_file","file_data":"data:audio/wav;base64,AQID","filename":"input.wav"}]}]}
            """, Gradium);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("hello", wire);
        Assert.Contains("native", wire);
    }

    [Fact]
    public async Task Gradium_Vercel_speech_uses_WebSocket_setup_and_preserves_raw_frames()
    {
        Uri? loopback = null;
        var received = new TaskCompletionSource<(JsonNode Setup, JsonNode Text, JsonNode End)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await FixtureHost.StartAsync(chatQTGuardGradium: true,
            configure: services => services.AddHttpClient("gradium").ConfigurePrimaryHttpMessageHandler(() => new LoopbackSocket(() => loopback!)),
            configureApp: app =>
            {
                app.UseWebSockets();
                app.MapGet("/api/speech/tts", async (HttpContext context) =>
                {
                    if (context.Request.Headers["x-api-key"] != Gradium.Item2) { context.Response.StatusCode = 401; return; }
                    using var socket = await context.WebSockets.AcceptWebSocketAsync();
                    var ct = context.RequestAborted;
                    var buffer = new byte[4096];
                    var setup = await Receive();
                    await Send("""{"type":"ready","info":{"nested":1}}""");
                    received.SetResult((setup, await Receive(), await Receive()));
                    await Send("""{"type":"audio","audio":"AQID","details":{"chunk":2}}""");
                    await Send("""{"type":"end_of_stream","details":{"end":3}}""");
                    await socket.ReceiveAsync(buffer.AsMemory(), ct);

                    async Task<JsonNode> Receive()
                    {
                        var result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                        return JsonNode.Parse(buffer.AsSpan(0, result.Count))!;
                    }
                    ValueTask Send(string value) => socket.SendAsync(Encoding.UTF8.GetBytes(value).AsMemory(), WebSocketMessageType.Text, true, ct);
                });
            });
        loopback = host.Client.BaseAddress;
        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"gradium/default/ava","outputFormat":{"type":"pcm","rate":24000},"includeRawChunks":true,
             "text":[{"type":"text","text":"he"},{"type":"text","text":"llo"}],"providerOptions":{"gradium":{"future":{"enabled":true}}}}
            """, Gradium);
        var frames = (await GatewayTests.Success(stream)).Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var audio = Assert.Single(frames, frame => (string?)frame["type"] == "audio");
        Assert.Equal("AQID", (string?)audio["audio"]);
        Assert.Equal(24000, (int?)audio["audioFormat"]!["rate"]);
        Assert.Equal(2, (int?)audio["providerMetadata"]!["gradium"]!["details"]!["chunk"]);
        Assert.Contains(frames, frame => (int?)frame["rawValue"]?["info"]?["nested"] == 1);
        Assert.Equal(3, (int?)frames[^1]["providerMetadata"]!["gradium"]!["events"]![1]!["details"]!["end"]);
        var (setup, text, end) = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("setup", (string?)setup["type"]);
        Assert.Equal("ava", (string?)setup["voice_id"]);
        Assert.Equal("pcm_24000", (string?)setup["output_format"]);
        Assert.True((bool?)setup["future"]!["enabled"]);
        Assert.Equal("hello", (string?)text["text"]);
        Assert.Equal("end_of_stream", (string?)end["type"]);
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Ndjson(params string[] lines) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Join('\n', lines), Encoding.UTF8, "application/x-ndjson")
    };

    private sealed class LoopbackSocket(Func<Uri> address) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Contains(request.RequestUri!.Scheme, new[] { "wss", "https" });
            Assert.Equal("eu.api.gradium.ai", request.RequestUri.Host);
            request.RequestUri = new UriBuilder(new Uri(address(), request.RequestUri.PathAndQuery)) { Scheme = "ws" }.Uri;
            return base.SendAsync(request, ct);
        }
    }
}
