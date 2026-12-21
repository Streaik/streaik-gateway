using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Dowse;

namespace Streaik.Gateway.Tests;

public sealed class DowseTests
{
    private const string Responses = "/v1/responses", Web = "/api/chat", Chat = "/v1/chat/completions", Messages = "/v1/messages";
    private static readonly (string Name, string Value) Key = ("X-Dowse-Key", "dowse-fixture-secret");
    private const string ResearchResult = """
        {"id":"run_123","status":"completed","answer":"# Report\n\nIt works [1]. Verified again [1].","coverage":"partial",
         "structured":{"works":true},"unanswered":[{"question":"Other claims?","reason":"insufficient sources"}],
         "citations":[{"id":1,"url":"https://example.test/evidence","title":"Evidence","quote":"Exact quote","location":"section 2","verified":false}],
         "sources":[{"url":"https://example.test/evidence","status":"read"}],"unverified_claims":true,
         "usage":{"credits":20,"remaining_credits":180},"request_id":"research_req"}
        """;

    [Fact]
    public async Task Discovery_lists_exactly_the_approved_models_without_calling_Dowse()
    {
        await using var host = await Start(request => throw new InvalidOperationException(request.Path));
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("dowse/", await GatewayTests.Success(unconfigured));
        using var configured = await host.GetAsync("/v1/models", Key);
        var rows = JsonNode.Parse(await GatewayTests.Success(configured))!["data"]!.AsArray()
            .Where(item => ((string)item!["id"]!).StartsWith("dowse/", StringComparison.Ordinal)).ToArray();
        string[] engines = ["chatgpt", "google", "ai_mode", "bing_ai", "gemini", "naver_ai", "baidu_ai", "ddg_assist", "duck_ai", "brave_ai", "reddit_answers", "meta_ai", "bing"];
        string[] levels = ["low", "medium", "high", "deep"];
        string[] expected = ["dowse/extract", "dowse/parse", .. engines.Select(value => "dowse/visibility/" + value), .. levels.Select(value => "dowse/research/" + value)];
        Assert.Equal(expected.Order(), rows.Select(row => (string)row!["id"]!).Order());
        Assert.All(rows, row => Assert.Equal("language", (string?)row!["type"]));
        using var unsupported = await host.PostAsync(Responses, """{"model":"dowse/search","input":"not supported"}""", Key);
        Assert.False(unsupported.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Extract_batches_linked_files_and_text_without_fetching_URLs_and_preserves_partial_results()
    {
        const string signed = "https://example.test/report.docx?signature=private-value";
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/extract", request.Path);
            Assert.Equal(new[] { "https://example.test/blocked", signed, "https://example.test/page" },
                request.Body!["urls"]!.AsArray().Select(value => (string)value!));
            Assert.Equal("basic", (string?)request.Body["extract_depth"]);
            Assert.Equal("release notes", (string?)request.Body["query"]);
            Assert.True((bool?)request.Body["main_content"]);
            Assert.Equal(1500, (int?)request.Body["max_chars"]);
            Assert.Null(request.Body["api_key"]);
            Assert.Null(request.Body["unknown_option"]);
            return FixtureHost.Json($$$"""
                {"success":true,"results":[{"url":"{{{signed}}}","title":"Report","content":"# Report","raw_content":"Report source","document_chars":50},
                  {"url":"https://example.test/blocked","content":"Sign in","content_status":"login_wall"}],
                 "failed_results":[{"url":"https://example.test/page","error":"not found"}],
                 "usage":{"credits":2,"remaining_credits":198,"pages":{"normal":1}},"request_id":"extract_req"}
                """);
        });
        using var response = await host.PostAsync(Web, $$$$"""
            {"model":"dowse/extract","messages":[{"id":"u","role":"user","parts":[
              {"type":"file","mediaType":"application/vnd.openxmlformats-officedocument.wordprocessingml.document","url":"{{{{signed}}}}","filename":"report.docx"},
              {"type":"text","text":"Read [this page](https://example.test/page)."}]}],
             "providerMetadata":{"dowse":{"urls":["https://example.test/blocked"],"extract_depth":"basic","query":"release notes","main_content":true,"max_chars":1500,
                "api_key":"ignored-secret","unknown_option":true}}}
            """, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("# Report", wire);
        Assert.Contains("source-url", wire);
        Assert.Contains("login_wall", wire);
        Assert.Contains("failed_results", wire);
        Assert.Contains("\"credits\":2", wire);
        Assert.DoesNotContain("private-value", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Web)]
    [InlineData(Responses)]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Parse_posts_multipart_and_returns_markdown_and_credits(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/parse", request.Path);
            Assert.StartsWith("multipart/form-data;", request.ContentType);
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("report.pdf", request.RawBody);
            Assert.Contains("%PDF", request.RawBody);
            Assert.Contains("name=max_chars", request.RawBody);
            Assert.Contains("5000", request.RawBody);
            Assert.Contains("markdown", request.RawBody);
            Assert.DoesNotContain("api_key", request.RawBody);
            return FixtureHost.Json("""{"filename":"report.pdf","title":"Report","content":"## Page one","pages":12,"success":true,"usage":{"credits":4,"remaining_credits":196}}""");
        });
        const string settings = """{"dowse":{"format":"markdown","max_chars":5000,"api_key":"ignored-secret"}}""";
        var body = route switch
        {
            Web => $$"""{"model":"dowse/parse","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,JVBERg==","filename":"report.pdf"}]}],"providerMetadata":{{settings}}}""",
            Responses => $$"""{"model":"dowse/parse","input":[{"role":"user","content":[{"type":"input_file","filename":"report.pdf","file_data":"JVBERg=="}]}],"providerOptions":{{settings}}}""",
            Chat => $$$"""{"model":"dowse/parse","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"report.pdf","file_data":"JVBERg=="}}]}],"providerOptions":{{{settings}}}}""",
            _ => $$$"""{"model":"dowse/parse","max_tokens":128,"messages":[{"role":"user","content":[{"type":"document","title":"report.pdf","source":{"type":"base64","media_type":"application/pdf","data":"JVBERg=="}}]}],"providerOptions":{{{settings}}}}"""
        };
        using var response = await host.PostAsync(route, body, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("## Page one", wire);
        Assert.Contains("remaining_credits", wire);
        Assert.Contains("\"credits\":4", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Invalid_uploads_are_rejected_before_upstream_and_scanned_pdf_diagnostics_survive()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/parse", request.Path);
            return FixtureHost.Json("""{"error":"This PDF is scanned images; text recognition is not supported yet"}""", HttpStatusCode.UnprocessableEntity);
        });
        var encoded = Convert.ToBase64String(new byte[4 * 1024 * 1024 + 1]);
        using var oversized = await host.PostAsync(Responses, $$"""
            {"model":"dowse/parse","input":[{"role":"user","content":[
              {"type":"input_file","filename":"small.pdf","file_data":"JVBERg=="},
              {"type":"input_file","filename":"big.pdf","file_data":"{{encoded}}"}]}]}
            """, Key);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var linked = await host.PostAsync(Responses, """
            {"model":"dowse/parse","input":[{"role":"user","content":[{"type":"input_file","file_url":"https://example.test/report.pdf"}]}]}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, linked.StatusCode);
        Assert.Empty(host.Requests);
        using var scanned = await host.PostAsync(Responses, """
            {"model":"dowse/parse","input":[{"role":"user","content":[{"type":"input_file","filename":"scan.pdf","file_data":"JVBERg=="}]}]}
            """, Key);
        Assert.False(scanned.IsSuccessStatusCode);
        Assert.Contains("scanned images", await scanned.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Parse_keeps_reported_charges_for_successful_documents_in_a_mixed_batch()
    {
        await using var host = await Start(request => request.RawBody!.Contains("scan.pdf", StringComparison.Ordinal)
            ? FixtureHost.Json("""{"error":"This PDF is scanned images"}""", HttpStatusCode.UnprocessableEntity)
            : FixtureHost.Json(request.RawBody.Contains("table.csv", StringComparison.Ordinal)
                ? """{"filename":"table.csv","content":"CSV","usage":{"credits":2,"remaining_credits":94}}"""
                : """{"filename":"report.pdf","content":"PDF","usage":{"credits":4,"remaining_credits":96}}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"dowse/parse","input":[{"role":"user","content":[
              {"type":"input_file","filename":"report.pdf","file_data":"JVBERg=="},
              {"type":"input_file","filename":"scan.pdf","file_data":"JVBERg=="},
              {"type":"input_file","file_data":"data:text/csv;base64,QSxC","filename":"table.csv"}]}]}
            """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("PDF\n\nCSV", (string?)result["output"]![0]!["content"]![0]!["text"]);
        var native = result["providerMetadata"]!["dowse"]!;
        Assert.Equal(6, (int?)native["usage"]!["credits"]);
        Assert.Equal(94, (int?)native["usage"]!["remaining_credits"]);
        Assert.Equal("scan.pdf", (string?)Assert.Single(native["failed_results"]!.AsArray())!["filename"]);
        Assert.Equal(new[] { "/v1/parse", "/v1/parse", "/v1/parse" }, host.Requests.Select(call => call.Path));
    }

    [Fact]
    public async Task Extract_rejects_non_HTTP_URLs_and_returns_empty_batches_with_native_failure_details()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/extract", request.Path);
            Assert.Equal("https://example.test/missing", (string?)Assert.Single(request.Body!["urls"]!.AsArray()));
            return FixtureHost.Json("""{"success":false,"results":[],"failed_results":[{"url":"https://example.test/missing","error":"not found"}],"usage":{"credits":0}}""");
        });
        using var invalid = await host.PostAsync(Responses, """
            {"model":"dowse/extract","providerOptions":{"dowse":{"urls":["file:///report.pdf"]}}}
            """, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var empty = await host.PostAsync(Responses, """{"model":"dowse/extract","input":"https://example.test/missing"}""", Key);
        var result = JsonNode.Parse(await GatewayTests.Success(empty))!;
        var native = result["providerMetadata"]!["dowse"]!;
        Assert.Equal(0, (int?)native["usage"]!["credits"]);
        Assert.Equal("not found", (string?)native["raw"]!["failed_results"]![0]!["error"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Visibility_projects_selected_engine_results_and_retains_native_citation_relationships()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/visibility", request.Path);
            Assert.Equal("google", (string?)Assert.Single(request.Body!["engines"]!.AsArray()));
            Assert.Equal("Question", (string?)request.Body["prompt"]);
            Assert.Equal("US", (string?)request.Body["country"]);
            Assert.Equal("Chicago,Illinois,United States", (string?)request.Body["location"]);
            Assert.True((bool?)request.Body["include"]!["html"]);
            return FixtureHost.Json("""
                {"results":{"google":{"status":"ok","quality":"uncertain","ai_overview":{"markdown":"**Answer** with evidence.","html":"<b>Answer</b>",
                 "sources":[{"position":1,"url":"https://example.test/reference","title":"Source"},{"position":2,"url":null,"url_resolved":false,"domain":"example.org"}],
                 "citations":[{"position":1,"source_positions":[1,2],"text":"with evidence"}]},
                 "organic":[{"position":1,"url":null,"title":"Unresolved","url_resolved":false},{"position":2,"url":"https://example.test/organic","title":"Organic"}]}},
                 "usage":{"credits":3,"credits_detail":{"google":3},"remaining_credits":197}}
                """);
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"dowse/visibility/google","input":"Question","providerOptions":{"dowse":{
               "engines":["chatgpt","bing"],"country":"US","location":"Chicago,Illinois,United States","include":{"html":true}}}}
            """, Key);
        var payload = JsonNode.Parse(await GatewayTests.Success(response))!;
        var part = payload["output"]![0]!["content"]![0]!;
        Assert.Contains("**Answer** with evidence.", (string?)part["text"]);
        Assert.Contains("Unresolved", (string?)part["text"]);
        var annotations = part["annotations"]!.AsArray();
        Assert.Equal(2, annotations.Count);
        Assert.Equal(11, (int?)annotations[0]!["start_index"]);
        Assert.Equal("https://example.test/reference", (string?)annotations[0]!["url"]);
        var native = payload["providerMetadata"]!["dowse"]!;
        Assert.Equal(3, (int?)native["usage"]!["credits_detail"]!["google"]);
        Assert.Equal("[1,2]", native["raw"]!["results"]!["google"]!["ai_overview"]!["citations"]![0]!["source_positions"]!.ToJsonString());
        Assert.Null(payload["usage"]!["total_tokens"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Visibility_no_answer_preserves_the_provider_message_and_actual_zero_charge()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("meta_ai", (string?)Assert.Single(request.Body!["engines"]!.AsArray()));
            return FixtureHost.Json("""{"results":{"meta_ai":{"status":"no_answer","message":"Declined this prompt"}},"usage":{"credits":0,"remaining_credits":100}}""");
        });
        using var response = await host.PostAsync(Chat, """{"model":"dowse/visibility/meta_ai","messages":[{"role":"user","content":"Question"}]}""", Key);
        var payload = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("Declined this prompt", (string?)payload["choices"]![0]!["message"]!["content"]);
        Assert.Equal(0, (int?)payload["metadata"]!["dowse"]!["usage"]!["credits"]);
    }

    [Fact]
    public async Task Buffered_research_preserves_native_schema_output_and_citation_markers()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/research", request.Path);
            Assert.Equal("medium", (string?)request.Body!["level"]);
            Assert.Equal("Question", (string?)request.Body["query"]);
            Assert.Equal("report", (string?)request.Body["output"]);
            Assert.True((bool?)request.Body["stream"]);
            Assert.Equal("boolean", (string?)request.Body["output_schema"]!["properties"]!["works"]!["type"]);
            Assert.Equal("https://example.test/starting", (string?)request.Body["urls"]![0]);
            Assert.Equal("excluded.test", (string?)request.Body["exclude_domains"]![0]);
            Assert.Equal("example.test", (string?)request.Body["include_domains"]![0]);
            return Sse("event: run\ndata: {\"id\":\"run_123\",\"status\":\"running\"}\n\n" + Event("result", ResearchResult));
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"dowse/research/medium","input":"Question","text":{"format":{"type":"json_schema","name":"report","schema":{"type":"object","properties":{"works":{"type":"boolean"}}}}},
             "providerOptions":{"dowse":{"output":"report","urls":["https://example.test/starting"],"include_domains":["example.test"],"exclude_domains":["excluded.test"],"level":"deep","stream":false}}}
            """, Key);
        var payload = JsonNode.Parse(await GatewayTests.Success(response))!;
        var result = payload["providerMetadata"]!["dowse"]!;
        Assert.Equal(20, (int?)result["usage"]!["credits"]);
        Assert.True((bool?)result["raw"]!["structured"]!["works"]);
        Assert.False((bool?)result["raw"]!["citations"]![0]!["verified"]);
        var part = payload["output"]![0]!["content"]![0]!;
        var text = (string)part["text"]!;
        var markers = part["annotations"]!.AsArray();
        Assert.Equal(2, markers.Count);
        Assert.All(markers, marker => Assert.Equal("[1]", text[(int)marker!["start_index"]!..(int)marker["end_index"]!]));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Vercel_research_delivers_progress_before_completion_and_keeps_citations()
    {
        var pipe = new Pipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/research", request.Path);
            Assert.Equal("deep", (string?)request.Body!["level"]);
            return new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new("text/event-stream") } } };
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Web)
        {
            Content = new StringContent("""{"model":"dowse/research/deep","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Question"}]}]}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Key.Name, Key.Value);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Event("run", """{"id":"run_123"}""") + ": heartbeat\n\n"
            + Event("step", """{"message":"Checking the source"}""") + Event("source", """{"url":"https://example.test/evidence","status":"read"}""")), timeout.Token);
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var seen = new StringBuilder();
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            seen.AppendLine(line);
            if (line.Contains("Checking the source", StringComparison.Ordinal)) break;
        }
        Assert.Contains("Checking the source", seen.ToString());
        Assert.Contains("message-metadata", seen.ToString());
        Assert.DoesNotContain("# Report", seen.ToString());
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Event("result", ResearchResult)), timeout.Token);
        await pipe.Writer.CompleteAsync();
        var remaining = await reader.ReadToEndAsync(timeout.Token);
        Assert.Contains("# Report", remaining);
        Assert.Contains("source-url", remaining);
        Assert.Contains("Exact quote", remaining);
        Assert.Contains("\"credits\":20", remaining);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Research_attaches_to_an_accepted_run_without_following_location_and_cancels_on_disconnect()
    {
        var pipe = new Pipe();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = await Start(request =>
        {
            switch (request.Path)
            {
                case "/v1/research":
                    var response = FixtureHost.Json("""{"id":"run_123","status":"pending"}""", HttpStatusCode.Accepted);
                    response.Headers.Location = new("https://example.test/do-not-follow");
                    return response;
                case "/v1/research/run_123/events":
                    return new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) { Headers = { ContentType = new("text/event-stream") } } };
                case "/v1/research/run_123/cancel":
                    cancelled.TrySetResult();
                    return new(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses) { Content = new StringContent(
            """{"model":"dowse/research/low","input":"Question","stream":true}""", Encoding.UTF8, "application/json") };
        request.Headers.Add(Key.Name, Key.Value);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Event("step", """{"message":"Still running"}""")), timeout.Token);
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        while (await reader.ReadLineAsync(timeout.Token) is { } line && !line.Contains("Still running", StringComparison.Ordinal)) { }
        response.Dispose();
        await cancelled.Task.WaitAsync(timeout.Token);
        await pipe.Writer.CompleteAsync();
        Assert.Equal(new[] { "POST /v1/research", "GET /v1/research/run_123/events", "POST /v1/research/run_123/cancel" },
            host.Requests.Select(call => $"{call.Method} {call.Path}"));
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Web)]
    public async Task Research_error_is_terminal_and_does_not_cancel_or_retry_a_finished_run(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/research", request.Path);
            Assert.Equal("high", (string?)request.Body!["level"]);
            return Sse(Event("run", """{"id":"run_123"}""") + Event("error", """{"error":{"message":"Research could not find a source"},"usage":{"credits":0}}""")
                + Event("result", ResearchResult));
        });
        var body = route == Responses ? """{"model":"dowse/research/high","input":"Question","stream":true}"""
            : """{"model":"dowse/research/high","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Question"}]}]}""";
        using var response = await host.PostAsync(route, body, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Research could not find a source", wire);
        Assert.Contains("\"credits\":0", wire);
        var terminal = route == Responses ? "\"type\":\"response.failed\"" : "\"type\":\"error\"";
        Assert.Single(wire.Split('\n'), line => line.StartsWith("data:", StringComparison.Ordinal) && line.Contains(terminal, StringComparison.Ordinal));
        Assert.DoesNotContain("response.completed", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, "annotations")]
    [InlineData(Messages, "citations_delta")]
    public async Task Translated_research_streams_keep_citations_progress_and_credits(string route, string citationField)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/research", request.Path);
            return Sse(Event("run", """{"id":"run_123"}""") + Event("step", """{"message":"Collecting sources"}""") + Event("result", ResearchResult));
        });
        var body = route == Chat ? """{"model":"dowse/research/medium","messages":[{"role":"user","content":"Question"}],"stream":true}"""
            : """{"model":"dowse/research/medium","max_tokens":128,"messages":[{"role":"user","content":"Question"}],"stream":true}""";
        using var response = await host.PostAsync(route, body, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Collecting sources", wire);
        Assert.Contains(citationField, wire);
        Assert.Contains("Exact quote", wire);
        Assert.Contains("\"credits\":20", wire);
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage Sse(string frames) => new(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };

    private static string Event(string name, string json) => $"event: {name}\n" + string.Concat(json.Split('\n').Select(line => $"data: {line.TrimEnd('\r')}\n")) + "\n";

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.dowse.dev", request.Host);
            Assert.Equal($"Bearer {Key.Value}", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Key.Name));
            return handler(request);
        }, services => services.AddDowse(), additionalHttpClients: ["dowse"]);
}
