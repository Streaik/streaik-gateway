using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.GeneralCompute;
using Streaik.Providers.GreenPT;
using Streaik.Providers.Inferel;

namespace Streaik.Gateway.Tests;

public sealed class GeneralComputeGreenPTInferelTests
{
    private static readonly (string, string) General = ("X-generalcompute-Key", "general-test-key");
    private static readonly (string, string) Green = ("X-greenpt-Key", "green-test-key");
    private static readonly (string, string) Inferel = ("X-inferel-Key", "inferel-test-key");
    private const string Queue = "/api/v1/queue/apikey/";

    [Theory]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", false)]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", true)]
    [InlineData("/v1/responses", "\"input\":\"hello\"", false)]
    [InlineData("/v1/responses", "\"input\":\"hello\"", true)]
    [InlineData("/v1/messages", "\"max_tokens\":20,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", false)]
    [InlineData("/v1/messages", "\"max_tokens\":20,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", true)]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}]", true)]
    public async Task GeneralCompute_UsesChatBridge(string path, string input, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var streamFlag = stream ? "true" : "false";
        using var response = await host.PostAsync(path, $$"""{"model":"generalcompute/vendor/lm",{{input}},"stream":{{streamFlag}}}""", General);
        await Ensure(response);
        Assert.Contains("hello", await response.Content.ReadAsStringAsync());
        var call = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", call.Path);
        Assert.Equal("vendor/lm", (string?)call.Body!["model"]);
        Assert.Equal("Bearer " + General.Item2, call.Headers["Authorization"]);
    }

    [Fact]
    public async Task Catalog_PublishesQualifiedIdsAndNativeTypes()
    {
        await using var host = await Start(req => (req.Host, req.Path) switch
        {
            ("api.generalcompute.com", "/v1/public/models") => FixtureHost.Json("""{"data":[{"id":"vendor/lm","name":"Model"}]}"""),
            ("api.greenpt.ai", "/v1/models") => FixtureHost.Json("""[{"id":"green-s"},{"id":"green-embedding"}]"""),
            ("inference.inferel.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/lm","pricing":{"prompt":"0.0001","completion":0.0002}}]}"""),
            ("console.inferel.ai", Queue + "models") => FixtureHost.Json("""{"model_ids":["studio","movie"]}"""),
            ("console.inferel.ai", Queue + "models/studio") => FixtureHost.Json("""{"model_type":"image"}"""),
            ("console.inferel.ai", Queue + "models/movie") => FixtureHost.Json("""{"model_type":"video"}"""),
            _ => FixtureHost.Reply(req)
        });
        using var response = await host.GetAsync("/v1/models", General, Green, Inferel);
        var models = (await Read(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m!["id"] == "generalcompute/vendor/lm");
        Assert.Contains(models, m => (string?)m!["id"] == "inferel/studio" && (string?)m["type"] == "image");
        Assert.Contains(models, m => (string?)m!["id"] == "inferel/movie" && (string?)m["type"] == "video");
        Assert.Single(models, m => (string?)m!["id"] == "greenpt/green-s" && (string?)m["type"] == "transcription");
        Assert.DoesNotContain("Authorization", host.Requests.Single(r => r.Path == "/v1/public/models").Headers.Keys);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", false)]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", true)]
    [InlineData("/v1/responses", "\"input\":\"hello\"", false)]
    [InlineData("/v1/responses", "\"input\":\"hello\"", true)]
    [InlineData("/v1/messages", "\"max_tokens\":20,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", false)]
    [InlineData("/v1/messages", "\"max_tokens\":20,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]", true)]
    public async Task Inferel_PreservesNativeTextProtocols(string path, string input, bool stream)
    {
        await using var host = await Start(req => req.Host == "console.inferel.ai" ? FixtureHost.Json("{}", HttpStatusCode.NotFound) : FixtureHost.Reply(req));
        var streamFlag = stream ? "true" : "false";
        using var response = await host.PostAsync(path, $$"""
            {"model":"inferel/chat",{{input}},"stream":{{streamFlag}},"inferel":{"future_setting":null,"model":"other","stream":false,"authorization":"do-not-forward"} }
            """, Inferel);
        await Ensure(response);
        Assert.Contains(path == "/v1/messages" && stream ? "future_content" : "future_response", await response.Content.ReadAsStringAsync());
        var upstream = Assert.Single(host.Requests, r => r.Host == "inference.inferel.ai");
        Assert.Equal(path, upstream.Path);
        Assert.Equal("chat", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, (bool?)upstream.Body["stream"]);
        Assert.True(upstream.Body.AsObject().ContainsKey("future_setting"));
        Assert.Null(upstream.Body["future_setting"]);
        Assert.False(upstream.Body.AsObject().ContainsKey("authorization"));
        if (path == "/v1/messages") Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task GreenPT_RoutesDecisionsRerankingAndPrerecordedAudio()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/rerank" => FixtureHost.Json("""{"results":[{"index":0,"relevance_score":0.75}],"future_stat":null}"""),
            "/v1/systemone" => FixtureHost.Json("""{"model":"metis","answers":{"question-0":{"type":"noul","noul":0.75}},"usage":{"input_tokens":2,"output_tokens":1},"future_stat":null}"""),
            var path when path.StartsWith("/v1/listen?", StringComparison.Ordinal) => FixtureHost.Json("""
                {"metadata":{"duration":1.0,"native_id":"abc"},"results":{"channels":[{"detected_language":"en","alternatives":[{"transcript":"hello","words":[{"word":"hello","start":0,"end":1}]}]}]}}
                """),
            _ => FixtureHost.Reply(req)
        });
        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"greenpt/green-rerank","query":"q","documents":{"type":"text","values":["d"]},"providerOptions":{"greenpt":{"return_documents":true}}}
            """, Green);
        Assert.Contains("future_stat", (await Read(rerank))["providerMetadata"]!["greenpt"]!.ToJsonString());
        Assert.True((bool?)host.Requests.Single(r => r.Path == "/v1/rerank").Body!["return_documents"]);
        using var decision = await host.PostAsync("/v1/decisions", """
            {"model":"greenpt/metis","input":"A shipment","questions":[{"name":"flag","type":"predicate","instructions":"Is it damaged?"}]}
            """, Green);
        Assert.Equal(0.75, (double?)((await Read(decision))["answers"]!.AsArray()[0]!["probability"]));
        using var multipart = new MultipartFormDataContent { { new StringContent("greenpt/green-s"), "model" }, { new StringContent("true"), "stream" },
            { new StringContent("{\"greenpt\":{\"diarize\":true,\"future\":null}}"), "providerOptions" } };
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("audio/wav");
        multipart.Add(file, "file", "sample.wav");
        using var audio = await host.PostFormAsync("/v1/audio/transcriptions", multipart, Green);
        await Ensure(audio);
        var events = await audio.Content.ReadAsStringAsync();
        Assert.Contains("transcript.text.done", events);
        Assert.Contains("native_id", events);
        var listen = host.Requests.Single(r => r.Path.StartsWith("/v1/listen?", StringComparison.Ordinal));
        Assert.StartsWith("audio/wav", listen.ContentType);
        Assert.Contains("diarize=true", listen.Path);
        Assert.Contains("future=null", listen.Path);
        Assert.Equal("Token " + Green.Item2, listen.Headers["Authorization"]);
    }

    [Fact]
    public async Task GreenPT_ConvertsSearchAndOcrToChatWithoutLosingRawResults()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/tools/websearch" => FixtureHost.Json("""{"results":[{"title":"A page","link":"https://example.com","snippet":"search result","future":null}]}"""),
            "/v1/tools/documents/convert/file" => FixtureHost.Json("""{"document":{"md_content":"# OCR result","extra":12}}"""),
            _ => FixtureHost.Reply(req)
        });
        using var search = await host.PostAsync("/v1/chat/completions", """
            {"model":"greenpt/green-web-search","messages":[{"role":"user","content":"search this"}],"greenpt":{"depth":null}}
            """, Green);
        Assert.Contains("future", (await Read(search))["providerMetadata"]!["greenpt"]!.ToJsonString());
        var upstream = host.Requests.Single(r => r.Path.EndsWith("/websearch", StringComparison.Ordinal));
        Assert.Equal("search this", (string?)upstream.Body!["query"]);
        Assert.True(upstream.Body.AsObject().ContainsKey("depth"));
        using var ocr = await host.PostAsync("/v1/chat/completions", """
            {"model":"greenpt/green-ocr","stream":true,"messages":[{"role":"user","content":[{"type":"file","file":{"filename":"sample.pdf","file_data":"data:application/pdf;base64,AQID"}}]}]}
            """, Green);
        await Ensure(ocr);
        Assert.Contains("# OCR result", await ocr.Content.ReadAsStringAsync());
        Assert.Contains("sample.pdf", host.Requests.Single(r => r.Path.EndsWith("/convert/file", StringComparison.Ordinal)).RawBody!);
    }

    [Fact]
    public async Task GreenPT_PreservesVercelSourcesAndScrapesUrlAttachments()
    {
        await using var host = await Start(req => req.Path switch
        {
            "/v1/tools/websearch" => FixtureHost.Json("""{"results":[{"title":"A page","link":"https://example.com","snippet":"A result"}]}"""),
            "/v1/tools/crawl/scrape" => FixtureHost.Json("""{"success":true,"data":{"markdown":"# Scraped","native_field":null}}"""),
            _ => FixtureHost.Reply(req)
        });
        using var search = await host.PostAsync("/api/chat", """
            {"model":"greenpt/green-web-search","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"example"}]}]}
            """, Green);
        await Ensure(search);
        var frames = await search.Content.ReadAsStringAsync();
        Assert.Contains("source-url", frames);
        Assert.Contains("https://example.com", frames);
        using var scrape = await host.PostAsync("/v1/chat/completions", """
            {"model":"greenpt/scraper","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"example","file_data":"https://example.com/page"}}]}]}
            """, Green);
        var scraped = await Read(scrape);
        Assert.Contains("# Scraped", scraped.ToJsonString());
        Assert.Contains("native_field", scraped["providerMetadata"]!["greenpt"]!.ToJsonString());
        Assert.Equal("https://example.com/page", (string?)host.Requests.Single(r => r.Path == "/v1/tools/crawl/scrape").Body!["url"]);
    }

    [Fact]
    public async Task Inferel_UploadsAndDownloadsWithoutCredentials_AndTracksProtectedVideoOperation()
    {
        await using var host = await Start(req => req.Path switch
        {
            Queue + "models/studio" => FixtureHost.Json("""{"type":"image","parameters":["text","image_url","width","height"]}"""),
            Queue + "models/movie" => FixtureHost.Json("""{"type":"video","parameters":["prompt","last_frame_url"]}"""),
            Queue + "upload-url" => FixtureHost.Json("""{"upload_url":"https://assets.example.com/upload?signature=hidden","public_url":"https://assets.example.com/input"}"""),
            Queue + "requests" when (string?)req.Body!["model"] == "studio" => FixtureHost.Json("""
                {"request_id":"image-job","status":"success","future":null,"outcome":{"media_urls":[{"type":"image","url":"https://assets.example.com/image?signature=hidden"}]}}
                """),
            Queue + "requests" => FixtureHost.Json("""{"request_id":"video-job","status":"queued"}"""),
            Queue + "requests/video-job" => FixtureHost.Json("""
                {"request_id":"video-job","status":"success","outcome":{"media_urls":[{"type":"video","url":"https://assets.example.com/video"}]}}
                """),
            "/upload?signature=hidden" => new(HttpStatusCode.OK),
            "/image?signature=hidden" => Asset("image/png"),
            "/video" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(req.Path)
        });
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"inferel/studio","prompt":"paint","size":"400x300","images":[{"image_url":"data:image/png;base64,AQID"}],"inferel":{"future":null}}
            """, Inferel);
        var edited = await Read(edit);
        Assert.Equal("AQID", (string?)edited["data"]![0]!["b64_json"]);
        Assert.DoesNotContain("signature=hidden", edited.ToJsonString());
        var image = host.Requests.Single(r => r.Path == Queue + "requests").Body!["payload"]!;
        Assert.Equal(400, (int?)image["width"]);
        Assert.Equal("https://assets.example.com/input", (string?)image["image_url"]);
        Assert.True(image.AsObject().ContainsKey("future"));
        using var video = await host.PostAsync("/api/videos", """{"model":"inferel/movie","prompt":"animate"}""", Inferel);
        var operation = (string)(await Read(video))["operation"]!;
        Assert.DoesNotContain("video-job", operation);
        using var status = await host.GetAsync("/api/videos/" + operation, Inferel);
        Assert.Contains("AQID", (await Read(status)).ToJsonString());
        Assert.All(host.Requests.Where(r => r.Host == "assets.example.com"), r => Assert.DoesNotContain("Authorization", r.Headers.Keys));
        Assert.Contains(host.Requests, r => r.Method == "PUT" && r.Host == "assets.example.com");
    }

    private static HttpResponseMessage Asset(string type)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task Inferel_TerminalImageFailureDoesNotFetchAssets(string status)
    {
        await using var host = await Start(req => req.Path switch
        {
            Queue + "models/studio" => FixtureHost.Json("""{"type":"image","parameters":["text"]}"""),
            Queue + "requests" => FixtureHost.Json($$"""{"status":"{{status}}","error":"rejected"}"""),
            _ => throw new InvalidOperationException(req.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"inferel/studio","prompt":"draw"}""", Inferel);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.All(host.Requests, r => Assert.Equal("console.inferel.ai", r.Host));
    }

    [Fact]
    public async Task Inferel_CancelsPendingImageWithoutResubmitting()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(req => req.Path switch
        {
            Queue + "models/studio" => FixtureHost.Json("""{"type":"image","parameters":["text"]}"""),
            Queue + "requests" => Pending(),
            _ => throw new InvalidOperationException(req.Path)
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations")
        {
            Content = new StringContent("""{"model":"inferel/studio","prompt":"draw"}""", System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Inferel.Item1, Inferel.Item2);
        var response = host.Client.SendAsync(request, cancel.Token);
        await submitted.Task.WaitAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
        Assert.Single(host.Requests, r => r.Path == Queue + "requests");

        HttpResponseMessage Pending()
        {
            submitted.SetResult();
            return FixtureHost.Json("""{"request_id":"image-job","status":"queued"}""");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddGeneralCompute().AddGreenPT().AddInferel().AddStreaikReferences(),
            additionalHttpClients: ["generalcompute", "greenpt", "inferel", "inferel-queue", "inferel-assets"]);

    private static async Task Ensure(HttpResponseMessage response)
        => Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        await Ensure(response);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
}
