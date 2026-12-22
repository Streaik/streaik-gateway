using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class CodeToolAttachmentTests
{
    private const string Chat = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Containers = "/v1/containers";
    private const string ContainerFiles = Containers + "/cntr_test/files";
    private const string Files = "/v1/files";
    private const string FilesBeta = "files-api-2025-04-14";
    private const string Data = "UEtmaXh0dXJl"; // PKfixture, enough to assert the decoded multipart payload.
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string Dotx = "application/vnd.openxmlformats-officedocument.wordprocessingml.template";
    private const string OpenAITools = """[{"type":"code_interpreter","container":{"type":"auto","memory_limit":"4g","file_ids":["file-preloaded"]}}]""";
    private const string AnthropicTools = """[{"type":"code_execution_20260521","name":"code_execution"}]""";
    private static readonly (string, string) OpenAIKey = ("X-OpenAI-Key", "fixture-key");
    private static readonly (string, string)[] AnthropicHeaders = [("X-Anthropic-Key", "fixture-key"), ("anthropic-version", "2023-06-01"),
        ("anthropic-beta", "code-execution-2025-08-25,other-beta")];

    [Theory]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Responses, false)]
    public async Task OpenAI_stages_Word_templates_and_preserves_automatic_container_options(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(OpenAIReply);
        var request = GatewayTests.Request(route, "openai/test", stream);
        SelectTools(request, route, "openai", OpenAITools);
        if (route == Chat) AddChatFile(request, "contract.dotx", Dotx);
        else request["input"] = ResponseInput("contract.dotx", Dotx);
        using var response = await host.PostAsync(route, request.ToJsonString(), OpenAIKey);
        Assert.Contains("hello", await GatewayTests.Success(response));

        Assert.Equal([Containers, ContainerFiles, Responses], host.Requests.Select(r => r.Path));
        Assert.All(host.Requests, r => Assert.Equal("Bearer fixture-key", r.Headers["Authorization"]));
        var created = host.Requests.First().Body!;
        Assert.Equal("4g", (string?)created["memory_limit"]);
        Assert.Equal("file-preloaded", (string?)created["file_ids"]![0]);
        Assert.Null(created["type"]);
        AssertMultipart(host.Requests.ElementAt(1), "contract.dotx", Dotx);
        var sent = host.Requests.Last();
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("cntr_test", (string?)sent.Body!["tools"]![0]!["container"]);
        Assert.Null(sent.Body["container"]);
        var input = sent.Body["input"]!.ToJsonString();
        Assert.Contains("/mnt/data/contract.dotx", input);
        Assert.DoesNotContain("input_file", input);
        Assert.DoesNotContain(Data, input);
    }

    [Theory]
    [InlineData(Chat, true)]
    [InlineData(Messages, true)]
    [InlineData(Messages, false)]
    public async Task Anthropic_uploads_Word_documents_and_merges_the_Files_beta(string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(AnthropicReply);
        var request = GatewayTests.Request(route, "anthropic/test", stream);
        SelectTools(request, route, "anthropic", AnthropicTools);
        if (route == Chat) AddChatFile(request, "contract.docx", Docx);
        else request["messages"]![0]!["content"] = MessageBlocks("contract.docx", Docx);
        using var response = await host.PostAsync(route, request.ToJsonString(), AnthropicHeaders);
        Assert.Contains("hello", await GatewayTests.Success(response));

        Assert.Equal([Files, Messages], host.Requests.Select(r => r.Path));
        Assert.All(host.Requests, r =>
        {
            Assert.Equal("fixture-key", r.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
        });
        var file = host.Requests.First();
        AssertMultipart(file, "contract.docx", Docx);
        Assert.Equal(FilesBeta, file.Headers["anthropic-beta"]);
        var sent = host.Requests.Last();
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(["code-execution-2025-08-25", "other-beta", FilesBeta], sent.Headers["anthropic-beta"].Split(','));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(AnthropicTools), sent.Body!["tools"]));
        var blocks = sent.Body["messages"]![0]!["content"]!.AsArray();
        var block = Assert.Single(blocks, b => (string?)b?["type"] == "container_upload")!;
        Assert.Equal("file_contract", (string?)block["file_id"]);
        Assert.Null(block["source"]);
        Assert.DoesNotContain(Data, sent.RawBody);
    }

    [Theory]
    [InlineData("openai", false)]
    [InlineData("openai", true)]
    [InlineData("anthropic", false)]
    [InlineData("anthropic", true)]
    public async Task Chat_stages_only_files_from_the_latest_user_message(string provider, bool attach)
    {
        var openAI = provider == "openai";
        await using var host = await FixtureHost.StartAsync(openAI ? OpenAIReply : AnthropicReply);
        var request = GatewayTests.Request(Chat, $"{provider}/test", true);
        SelectTools(request, Chat, provider, openAI ? OpenAITools : AnthropicTools);
        AddChatFile(request, "previous.dotx", Dotx);

        // Adjacent user messages can coalesce into a single Anthropic wire message.
        request["messages"]!.AsArray().Add(JsonNode.Parse("""
            {"id":"user_2","role":"user","parts":[{"type":"text","text":"Follow up"}]}
            """));
        if (attach) AddChatFile(request, "contract.dotx", Dotx);
        using var response = await host.PostAsync(Chat, request.ToJsonString(), openAI ? [OpenAIKey] : AnthropicHeaders);
        await GatewayTests.Success(response);

        string[] expected = (openAI, attach) switch
        {
            (true, true) => [Containers, ContainerFiles, Responses],
            (true, false) => [Responses],
            (false, true) => [Files, Messages],
            _ => [Messages]
        };
        Assert.Equal(expected, host.Requests.Select(r => r.Path));
        if (attach) AssertMultipart(host.Requests.Single(r => r.Path == (openAI ? ContainerFiles : Files)), "contract.dotx", Dotx);
        var body = host.Requests.Last().RawBody;
        Assert.NotNull(body);
        Assert.Contains("previous.dotx", body);
        Assert.Contains("Follow up", body);
        Assert.DoesNotContain(Data, body);
        Assert.Equal(attach, body.Contains(openAI ? "/mnt/data/contract.dotx" : "file_contract", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Anthropic_text_follow_up_keeps_existing_file_references_and_the_Files_beta()
    {
        await using var host = await FixtureHost.StartAsync(AnthropicReply);
        var request = GatewayTests.Request(Messages, "anthropic/test", false);
        SelectTools(request, Messages, "anthropic", AnthropicTools);
        var previous = MessageBlocks("previous.docx", Docx);
        previous.Add(JsonNode.Parse("""{"type":"container_upload","file_id":"file_existing"}"""));
        request["messages"]![0]!["content"] = previous;
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"assistant","content":"I have the file."}"""));
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"Follow up"}"""));

        using var response = await host.PostAsync(Messages, request.ToJsonString(), AnthropicHeaders);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(Messages, sent.Path);
        Assert.Contains(FilesBeta, sent.Headers["anthropic-beta"].Split(','));
        Assert.Contains("file_existing", sent.RawBody);
        Assert.Contains("previous.docx", sent.RawBody);
        Assert.DoesNotContain(Data, sent.RawBody);
    }

    [Theory]
    [InlineData(Responses, "openai", null, null)]
    [InlineData(Responses, "openai", OpenAITools, "\"none\"")]
    [InlineData(Responses, "openai", OpenAITools, """{"type":"allowed_tools","mode":"auto","tools":[{"type":"web_search"}]}""")]
    [InlineData(Messages, "anthropic", null, null)]
    [InlineData(Messages, "anthropic", AnthropicTools, """{"type":"none"}""")]
    [InlineData(Messages, "anthropic", """[{"name":"code_execution","input_schema":{"type":"object"}}]""", null)]
    public async Task No_upload_when_execution_is_absent_disabled_or_a_custom_tool(string route, string provider, string? tools, string? choice)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply);
        var request = GatewayTests.Request(route, $"{provider}/test", false);
        if (tools is not null) SelectTools(request, route, provider, tools);
        if (choice is not null) request["tool_choice"] = JsonNode.Parse(choice);
        if (route == Responses) request["input"] = ResponseInput("report.pdf", "application/pdf");
        else request["messages"]![0]!["content"] = MessageBlocks("report.pdf", "application/pdf");

        using var response = await host.PostAsync(route, request.ToJsonString(), route == Responses ? [OpenAIKey] : AnthropicHeaders);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(route, sent.Path);
        Assert.Contains(Data, sent.RawBody);
        Assert.DoesNotContain(FilesBeta, sent.Headers.GetValueOrDefault("anthropic-beta") ?? "");
        if (tools is null) Assert.Null(sent.Body!["tools"]);
    }

    [Theory]
    [InlineData("openai", Responses)]
    [InlineData("anthropic", Messages)]
    public async Task Enabled_execution_does_not_fetch_remote_attachment_links(string provider, string route)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply);
        var request = GatewayTests.Request(Chat, $"{provider}/test", true);
        SelectTools(request, Chat, provider, provider == "openai" ? OpenAITools : AnthropicTools);
        const string remote = "https://files.example.test/demo.pdf";
        AddChatFile(request, "demo.pdf", "application/pdf", remote);
        using var response = await host.PostAsync(Chat, request.ToJsonString(), provider == "openai" ? [OpenAIKey] : AnthropicHeaders);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(route, sent.Path);
        Assert.Contains(remote, sent.RawBody);
    }

    [Fact]
    public async Task Anthropic_unsupported_chat_attachment_stays_blocked_if_tool_is_disabled()
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply);
        var request = GatewayTests.Request(Chat, "anthropic/test", true);
        SelectTools(request, Chat, "anthropic", AnthropicTools);
        request["toolChoice"] = "none";
        AddChatFile(request, "contract.docx", Docx);
        using var response = await host.PostAsync(Chat, request.ToJsonString(), AnthropicHeaders);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Responses, "openai")]
    [InlineData(Messages, "anthropic")]
    public async Task Malformed_embedded_data_is_rejected_before_upload(string route, string provider)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply);
        var request = GatewayTests.Request(route, $"{provider}/test", false);
        SelectTools(request, route, provider, provider == "openai" ? OpenAITools : AnthropicTools);
        if (route == Responses) request["input"] = ResponseInput("contract.docx", Docx, "invalid!");
        else request["messages"]![0]!["content"] = MessageBlocks("contract.docx", Docx, "invalid!");
        using var response = await host.PostAsync(route, request.ToJsonString(), provider == "openai" ? [OpenAIKey] : AnthropicHeaders);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("invalid base64", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    private static HttpResponseMessage OpenAIReply(FixtureHost.UpstreamRequest r) => r.Path switch
    {
        Containers => FixtureHost.Json("""{"id":"cntr_test"}"""),
        ContainerFiles => FixtureHost.Json("""{"id":"cfile_contract","path":"/mnt/data/contract.dotx"}"""),
        _ => FixtureHost.Reply(r)
    };

    private static HttpResponseMessage AnthropicReply(FixtureHost.UpstreamRequest r) => r.Path == Files
        ? FixtureHost.Json("""{"id":"file_contract"}""") : FixtureHost.Reply(r);

    private static void SelectTools(JsonObject request, string route, string provider, string tools)
    {
        if (route == Chat) request["providerMetadata"] = new JsonObject { [provider] = new JsonObject { ["tools"] = JsonNode.Parse(tools) } };
        else request["tools"] = JsonNode.Parse(tools);
    }

    private static void AddChatFile(JsonObject request, string filename, string mime, string? url = null) => request["messages"]!.AsArray().Last()!["parts"]!.AsArray().Add(
        new JsonObject { ["type"] = "file", ["url"] = url ?? $"data:{mime};base64,{Data}", ["filename"] = filename, ["mediaType"] = mime });

    private static JsonArray ResponseInput(string filename, string mime, string data = Data) => new(new JsonObject
    {
        ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "input_file", ["filename"] = filename, ["file_data"] = $"data:{mime};base64,{data}"
        })
    });

    private static JsonArray MessageBlocks(string filename, string mime, string data = Data) => new(new JsonObject
    {
        ["type"] = "document", ["title"] = filename, ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mime, ["data"] = data }
    });

    private static void AssertMultipart(FixtureHost.UpstreamRequest request, string filename, string mime)
    {
        Assert.Equal("POST", request.Method);
        Assert.Contains("name=file", request.RawBody);
        Assert.Contains(filename, request.RawBody);
        Assert.Contains($"Content-Type: {mime}", request.RawBody);
        Assert.Contains("\r\n\r\nPKfixture\r\n", request.RawBody);
    }
}
