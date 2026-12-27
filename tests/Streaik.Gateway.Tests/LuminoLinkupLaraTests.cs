using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Lara;
using Streaik.Providers.Linkup;
using Streaik.Providers.LuminoAI;

namespace Streaik.Gateway.Tests;

public sealed class LuminoLinkupLaraTests
{
    private static readonly (string, string) Lumino = ("X-LuminoAI-Key", "fixture-lumino-key");
    private static readonly (string, string) Linkup = ("X-Linkup-Key", "fixture-linkup-key");
    private static readonly (string, string) Lara = ("X-Lara-Key", "fixture-id:fixture-lara-secret");
    private const string Token = "fixture-lara-token";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";
    private const string Edits = "/v1/images/edits";

    [Fact]
    public async Task Models_require_credentials_and_share_Lara_IDs_across_types()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.laratranslate.com" => LaraReply(request),
            "api.luminoai.co.in" when request.Path == "/api/v1/models" && request.Headers["Authorization"] == "Bearer " + Lumino.Item2
                => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"},{"id":"embed","type":"embedding"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("linkup/research", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Lumino, Lara, Linkup);
        var models = (await Body(configured))["data"]!.AsArray();
        Assert.Equal("vendor", (string?)Assert.Single(models, model => (string?)model!["id"] == "luminoai/vendor/Model")!["owned_by"]);
        Assert.DoesNotContain(models, model => (string?)model!["id"] == "luminoai/embed");
        Assert.Contains(models, model => (string?)model!["id"] == "linkup/research" && (string?)model["type"] == "language");
        var matches = models.Where(model => (string?)model!["id"] == "lara/translate/fr-FR").ToArray();
        Assert.Equal(new[] { "image", "language" }, matches.Select(model => (string?)model!["type"]).Order().ToArray());
        Assert.All(matches, model => Assert.Equal("translate", (string?)Assert.Single(model!["tags"]!.AsArray())));
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(WebChat, true)]
    public async Task LuminoAI_reuses_native_chat_and_round_trips_extensions(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("api.luminoai.co.in", "/api/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Lumino.Item2, request.Headers["Authorization"]);
            Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
            Assert.Equal(stream, (bool?)request.Body["stream"] ?? false);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"nested":[false,0,null]}"""), request.Body["future"]));
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body["luminoai"]);
            return FixtureHost.Reply(request with { Path = Chat });
        });
        using var response = await host.PostAsync(route, Turn(route, "luminoai/vendor/Model", stream,
            """{"future":{"nested":[false,0,null]},"authorization":"forged","model":"forged","stream":false} """), Lumino);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, true)]
    [InlineData(WebChat, true)]
    public async Task Linkup_polls_once_and_returns_citations_and_native_task_fields(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.linkup.so", request.Host);
            Assert.Equal("Bearer " + Linkup.Item2, request.Headers["Authorization"]);
            if (request.Path == "/v1/research/task-1")
                return FixtureHost.Json("""{"id":"task-1","status":"completed","output":{"answer":"Research complete","sources":[{"url":"https://example.test/a","name":"Source A","snippet":"native"},{"url":"https://example.test/a","name":"duplicate"}]},"trace":{"values":[false,0,null]},"authorization":"fixture-linkup-key"}""");
            Assert.Equal(("POST", "/v1/research"), (request.Method, request.Path));
            Assert.Equal("input text", (string?)request.Body!["q"]);
            Assert.Equal("sourcedAnswer", (string?)request.Body["outputType"]);
            Assert.Equal("L", (string?)request.Body["reasoningDepth"]);
            Assert.Equal("[false,0,null]", request.Body["extra"]!.ToJsonString());
            return FixtureHost.Json("""{"id":"task-1","status":"queued"}""");
        });
        using var response = await host.PostAsync(route, Turn(route, "linkup/research", stream,
            """{"q":"forged","extra":[false,0,null]}"""), Linkup);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Research complete", wire);
        Assert.Contains("https://example.test/a", wire);
        Assert.Contains("\"trace\"", wire);
        Assert.DoesNotContain(Linkup.Item2, wire);
        if (route == WebChat) Assert.Contains("data-linkup-research-task", wire);
        Assert.Equal(new[] { "POST", "GET" }, host.Requests.Select(request => request.Method));
    }

    [Fact]
    public async Task Linkup_uses_structured_schema_from_existing_Responses_contract()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("structured", (string?)request.Body!["outputType"]);
            Assert.Equal("object", (string?)JsonNode.Parse((string)request.Body["structuredOutputSchema"]!)!["type"]);
            return FixtureHost.Json("""{"id":"task-2","status":"completed","output":{"answer":"value","extra":[false,0,null]}}""");
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"linkup/research","input":"input text","text":{"format":{"type":"json_schema","name":"report","schema":{"type":"object"}}}}
            """, Linkup);
        var output = (await Body(response))["output"]![0]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal("[false,0,null]", JsonNode.Parse(output)!["extra"]!.ToJsonString());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Linkup_failed_job_does_not_resubmit_and_redacts_authentication()
    {
        await using var host = await Start(request => request.Method == "POST" ? FixtureHost.Json("""{"id":"task-3","status":"queued"}""")
            : FixtureHost.Json("""{"id":"task-3","status":"failed","error":"Research failed with fixture-linkup-key"}"""));
        using var response = await host.PostAsync(Chat, Turn(Chat, "linkup/research", false, "{}"), Linkup);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(Linkup.Item2, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Linkup_cancels_pending_polling_after_disconnect()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            if (request.Method == "GET") polled.TrySetResult();
            return FixtureHost.Json("""{"id":"task-4","status":"pending"}""");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat) { Content = new StringContent(Turn(Chat, "linkup/research", false, "{}"), System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add(Linkup.Item1, Linkup.Item2);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = host.Client.SendAsync(request, ct.Token);
        await polled.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var unused = await pending; });
        Assert.Single(host.Requests, captured => captured.Method == "POST");
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(WebChat, true)]
    public async Task Lara_translates_text_with_raw_native_options_and_frames_the_final_snapshot(string route, bool stream)
    {
        await using var host = await Start(LaraReply);
        using var response = await host.PostAsync(route, Turn(route, "lara/translate/fr-FR", stream,
            """{"source":"en-US","noTrace":true,"target":"forged","q":"forged","extra":{"v":[false,0,null]}}"""), Lara);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Bonjour", wire);
        Assert.Contains("\"source_language\"", wire);
        Assert.Contains("[false,0,null]", wire);
        Assert.DoesNotContain(Token, wire);
        var translation = Assert.Single(host.Requests, request => request.Path == "/v2/translate");
        Assert.Equal("true", translation.Headers["X-No-Trace"]);
        Assert.Equal("fr-FR", (string?)translation.Body!["target"]);
        Assert.Equal("input text", (string?)translation.Body["q"]);
        Assert.Equal("en-US", (string?)translation.Body["source"]);
        Assert.Equal("[false,0,null]", translation.Body["extra"]!["v"]!.ToJsonString());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Lara_images_support_Vercel_and_OpenAI_multipart_completion_streams()
    {
        await using var host = await Start(LaraReply);
        using var sdk = await host.PostAsync("/api/images", """
            {"model":"lara/translate/fr-FR","prompt":"Translate the labels","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"lara":{"source":"en-US","model":"generative_fast","target":"forged","future":[false,0,null]}}}
            """, Lara);
        var sdkWire = await GatewayTests.Success(sdk);
        Assert.Contains("AQID", sdkWire);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("lara/translate/fr-FR"), "model");
        form.Add(new StringContent("Translate the labels"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"source":"en-US","imageModel":"GenerativeFast","future":[false,0,null]}"""), "lara");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }, "image", "labels.png");
        using var openai = await host.PostFormAsync(Edits, form, Lara);
        var wire = await GatewayTests.Success(openai);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("lara-request", wire);
        Assert.All(host.Requests.Where(request => request.Path == "/v2/images/translate"), image =>
        {
            Assert.Contains("fr-FR", image.RawBody);
            Assert.DoesNotContain("forged", image.RawBody);
            Assert.Contains("en-US", image.RawBody);
            Assert.Contains("generative_fast", image.RawBody);
            Assert.Contains("[false,0,null]", image.RawBody);
        });
        Assert.Equal(4, host.Requests.Count);
    }

    [Theory]
    [InlineData(Edits, """{"images":[{"image_url":"data:image/png;base64,AQID"}]}""")]
    [InlineData(Edits, """{"images":[{"image_url":"data:image/png;base64,AQID"}],"mask":{"image_url":"data:image/png;base64,AQID"},"lara":{"source":"en-US"}}""")]
    [InlineData("/v1/images/generations", "{}")]
    public async Task Lara_rejects_missing_source_masks_and_generation_before_sending(string route, string input)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        var payload = JsonNode.Parse(input)!.AsObject();
        payload["model"] = "lara/translate/fr-FR";
        payload["prompt"] = "Translate";
        using var response = await host.PostAsync(route, payload.ToJsonString(), Lara);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static HttpResponseMessage LaraReply(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.laratranslate.com", request.Host);
        if (request.Path == "/v2/auth")
        {
            Assert.StartsWith("Lara:", request.Headers["Authorization"]);
            Assert.Equal("fixture-id", (string?)request.Body!["id"]);
            Assert.DoesNotContain("fixture-lara-secret", request.RawBody);
            return FixtureHost.Json($$"""{"token":"{{Token}}"}""");
        }
        Assert.Equal("Bearer " + Token, request.Headers["Authorization"]);
        if (request.Path == "/v2/languages") return FixtureHost.Json("""["fr-FR","fr-fr","it-IT"]""");
        if (request.Path == "/v2/translate") return new(HttpStatusCode.OK) { Content = new StringContent("""
            {"translation":"draft"}
            {"translation":"Bonjour","source_language":"en-US","trace":{"v":[false,0,null]},"authorization":"fixture-lara-token"}
            """, System.Text.Encoding.UTF8, "application/x-ndjson") };
        Assert.Equal("/v2/images/translate", request.Path);
        Assert.StartsWith("multipart/form-data", request.ContentType);
        var image = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        image.Content.Headers.ContentType = new("image/png");
        image.Headers.Add("X-Request-Id", "lara-request");
        return image;
    }

    private static string Turn(string route, string model, bool stream, string options)
    {
        var input = route switch
        {
            Responses => """{"input":"input text"}""",
            WebChat => """{"messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"input text"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"input text"}],"max_tokens":32}"""
        };
        var json = JsonNode.Parse(input)!.AsObject();
        var provider = model.Split('/')[0];
        json["model"] = model;
        if (route != WebChat) json["stream"] = stream;
        if (route == WebChat) json["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else json[provider] = JsonNode.Parse(options);
        return json.ToJsonString();
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddLara().AddLinkup().AddLuminoAI(),
            additionalHttpClients: ["lara", "linkup", "luminoai"]);
}
