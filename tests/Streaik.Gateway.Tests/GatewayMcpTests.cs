using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Streaik.Mcp.Hosting;

namespace Streaik.Gateway.Tests;

public class GatewayMcpTests
{
    [Theory]
    [InlineData("ai-responses", "ai_responses_execute", "openai/test", "/v1/responses")]
    [InlineData("ai-chatcompletions", "ai_chat_completions_execute", "openai/test", "/v1/chat/completions")]
    [InlineData("ai-messages", "ai_messages_execute", "anthropic/test", "/v1/messages")]
    [InlineData("ai-images", "ai_images_generate", "openai/gpt-image-1", "/v1/images/generations")]
    public async Task Discovery_and_tool_invocation_use_the_gateway_contract(string id, string tool, string model, string apiPath)
    {
        var fixture = apiPath.EndsWith("generations", StringComparison.Ordinal)
            ? new Func<FixtureHost.UpstreamRequest, HttpResponseMessage>(_ => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"aGVsbG8="}]}""")) : null;
        await using var host = await FixtureHost.StartAsync(fixture, configureHost: builder =>
        {
            builder.Configuration[McpDiscovery.PublicBaseUrlSetting] = "https://gateway.example.test/prefix";
            builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true);
        }, configureApp: app =>
        {
            app.UseCors();
            app.MapStreaikGatewayMcp();
        });

        using var response = await host.Client.GetAsync("/v0.1/servers");
        var discovery = await ReadAsync(response);
        Assert.Equal(4, discovery["metadata"]!["count"]!.GetValue<int>());
        var server = Assert.Single(discovery["servers"]!.AsArray(), entry => entry!["server"]!["name"]!.GetValue<string>() == $"test.example.gateway/{id}")!["server"]!;
        var remote = server["remotes"]![0]!;
        Assert.Equal($"https://gateway.example.test/prefix/mcp/{id}", remote["url"]!.GetValue<string>());
        Assert.Equal("Bearer {provider_api_key}", remote["headers"]![0]!["value"]!.GetValue<string>());
        Assert.Null(server["_meta"]);

        var path = $"/mcp/{id}";
        using var listed = await SendAsync(host.Client, path, "tools/list");
        var advertised = Assert.Single((await ReadAsync(listed))["result"]!["tools"]!.AsArray())!;
        Assert.Equal(tool, advertised["name"]!.GetValue<string>());
        Assert.NotNull(advertised["inputSchema"]!["properties"]!["model"]);
        Assert.Null(advertised["inputSchema"]!["properties"]!["services"]);

        using var called = await SendAsync(host.Client, path, "tools/call", tool, model, bearer: "byok-1");
        var success = await ReadAsync(called);
        Assert.True(success["result"]?["structuredContent"] is JsonObject, success.ToJsonString());
        using var calledAgain = await SendAsync(host.Client, path, "tools/call", tool, model, bearer: "byok-2");
        Assert.NotNull((await ReadAsync(calledAgain))["result"]?["structuredContent"]);
        Assert.Equal(2, host.Requests.Count);
        foreach (var (request, index) in host.Requests.Select((request, index) => (request, index)))
        {
            Assert.Equal(apiPath, request.Path);
            Assert.Equal(model.Split('/')[1], request.Body!["model"]!.GetValue<string>());
            var anthropic = model.StartsWith("anthropic/", StringComparison.Ordinal);
            Assert.Equal(anthropic ? $"byok-{index + 1}" : $"Bearer byok-{index + 1}", request.Headers[anthropic ? "x-api-key" : "Authorization"]);
        }
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string method, string? tool = null, string? model = null, string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add(McpTransport.VersionHeader, McpTransport.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null) request.Headers.Add("Mcp-Name", tool);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        var parameters = new Dictionary<string, object> { ["_meta"] = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpTransport.ProtocolVersion,
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "Gateway tests", version = "1.0.0" },
        } };
        if (tool is not null)
        {
            parameters["name"] = tool;
            parameters["arguments"] = new { model, prompt = "Hello" };
        }
        request.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        return await client.SendAsync(request);
    }

    internal static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        var data = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {response.StatusCode}: {data}");
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            data = data.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return JsonNode.Parse(data)!;
    }
}
