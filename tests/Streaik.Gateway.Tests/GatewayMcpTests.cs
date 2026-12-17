using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Streaik.Mcp.Hosting;

namespace Streaik.Gateway.Tests;

public class GatewayMcpTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jv4sAAAAASUVORK5CYII=";
    private const string Jpeg = "/9j/4AAQSkZJRg==";
    private const string ImagesTool = "ai_images_generate";

    [Fact]
    public async Task Discovery_uses_the_public_authority_and_path_base_of_each_request()
    {
        await using var host = await FixtureHost.StartAsync(configureHost: builder =>
            builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true), configureApp: app =>
        {
            // Model a local trusted ingress that preserves the public Host and forwards the HTTPS scheme.
            app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto });
            app.UsePathBase("/prefix");
            app.UseRouting();
            app.UseCors();
            app.MapStreaikGatewayMcp();
        });

        foreach (var (authority, dnsNamespace) in new[] { ("ai.streaik.net", "net.streaik.ai"), ("gateway.example.test:8443", "test.example.gateway-8443") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/prefix/v0.1/servers");
            request.Headers.Host = authority;
            request.Headers.Add("X-Forwarded-Proto", "https");
            using var response = await host.Client.SendAsync(request);
            var discovery = await ReadAsync(response);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var servers = discovery["servers"]!.AsArray();
            Assert.Equal(4, servers.Count);
            Assert.Equal(servers.Count, discovery["metadata"]!["count"]!.GetValue<int>());
            foreach (var entry in servers)
            {
                var server = entry!["server"]!;
                var name = server["name"]!.GetValue<string>();
                Assert.StartsWith($"{dnsNamespace}/", name);
                var id = name[(dnsNamespace.Length + 1)..];
                Assert.Equal($"https://{authority}/prefix/{id}", server["remotes"]![0]!["url"]!.GetValue<string>());
            }
        }

        using var insecure = new HttpRequestMessage(HttpMethod.Get, "/prefix/v0.1/servers");
        insecure.Headers.Host = "ai.streaik.net";
        using var rejected = await host.Client.SendAsync(insecure);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Theory]
    [InlineData("ai-responses", "ai_responses_execute", "openai/test", "/v1/responses")]
    [InlineData("ai-chatcompletions", "ai_chat_completions_execute", "openai/test", "/v1/chat/completions")]
    [InlineData("ai-messages", "ai_messages_execute", "anthropic/test", "/v1/messages")]
    [InlineData("ai-images", ImagesTool, "openai/gpt-image-1", "/v1/images/generations")]
    public async Task Discovery_and_tool_invocation_use_the_gateway_contract(string id, string tool, string model, string apiPath)
    {
        var imageTool = tool == ImagesTool;
        var fixture = imageTool
            ? new Func<FixtureHost.UpstreamRequest, HttpResponseMessage>(_ => FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"{{Png}}"}]}""")) : null;
        await using var host = await FixtureHost.StartAsync(fixture, configureHost: builder =>
            builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true), configureApp: app =>
        {
            app.UseCors();
            app.MapStreaikGatewayMcp();
        });

        using var response = await host.Client.GetAsync("/v0.1/servers");
        var discovery = await ReadAsync(response);
        Assert.Equal(4, discovery["metadata"]!["count"]!.GetValue<int>());
        var baseAddress = host.Client.BaseAddress!;
        var server = Assert.Single(discovery["servers"]!.AsArray(), entry => entry!["server"]!["name"]!.GetValue<string>() == $"127.0.0.1-{baseAddress.Port}/{id}")!["server"]!;
        var remote = server["remotes"]![0]!;
        var path = $"/{id}";
        Assert.Equal(new Uri(baseAddress, path).AbsoluteUri, remote["url"]!.GetValue<string>());
        Assert.Equal("Bearer {provider_api_key}", remote["headers"]![0]!["value"]!.GetValue<string>());
        Assert.Null(server["_meta"]);

        using var legacy = await SendAsync(host.Client, $"/mcp/{id}", "tools/list");
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        using var listed = await SendAsync(host.Client, path, "tools/list");
        var advertised = Assert.Single((await ReadAsync(listed))["result"]!["tools"]!.AsArray())!;
        Assert.Equal(tool, advertised["name"]!.GetValue<string>());
        Assert.NotNull(advertised["inputSchema"]!["properties"]!["model"]);
        Assert.Null(advertised["inputSchema"]!["properties"]!["services"]);
        if (imageTool)
        {
            var schema = advertised["outputSchema"]!;
            Assert.Equal("object", (string?)schema["type"]);
            Assert.Equal(new[] { "providerMetadata", "response", "usage", "warnings" }, schema["properties"]!.AsObject().Select(p => p.Key).Order());
            if (schema["required"] is JsonArray required) Assert.DoesNotContain(required, x => (string?)x == "images");
        }

        using var called = await SendAsync(host.Client, path, "tools/call", tool, model, bearer: "byok-1");
        var success = await ReadAsync(called);
        Assert.True(success["result"]?["structuredContent"] is JsonObject, success.ToJsonString());
        if (imageTool)
        {
            var result = success["result"]!;
            AssertImage(result, "image/png", Png);
            Assert.Equal(model, (string?)result["structuredContent"]!["response"]!["modelId"]);
            Assert.Null(result["_meta"]?["gateway"]);
        }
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

    [Fact]
    public async Task Image_result_matches_the_sdk_images_api_without_repeating_the_jpeg_or_raw_cost()
    {
        const string model = "blackforestlabs/flux-3.1-image";
        await using var host = await FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            ("api.bfl.ai", "/v1/flux-3.1-image") when request.Headers["x-key"] == "bfl-key" => FixtureHost.Json(
                """{"id":"flux31","polling_url":"https://api.eu.bfl.ai/v1/get_result?id=flux31","cost":37}"""),
            ("api.eu.bfl.ai", "/v1/get_result?id=flux31") => FixtureHost.Json(
                """{"status":"Ready","result":{"sample":"https://delivery.eu.bfl.ai/result?sig=secret","diagnostics":{"mode":"fast"}}}"""),
            ("delivery.eu.bfl.ai", "/result?sig=secret") when !request.Headers.ContainsKey("x-key") => new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Convert.FromBase64String(Jpeg)) { Headers = { ContentType = new("application/octet-stream") } }
            },
            _ => throw new InvalidOperationException(request.Path)
        }, moonshotJinaBlackForestLabs: true, configureHost: AddGatewayMcp, configureApp: MapGatewayMcp);

        using var called = await SendAsync(host.Client, "/ai-images", "tools/call", ImagesTool, model, bearer: "bfl-key");
        var result = (await ReadAsync(called))["result"]!;
        AssertImage(result, "image/jpeg", Jpeg);
        Assert.Null(result["structuredContent"]!["cost"]);
        Assert.Equal(0.37m, (decimal?)result["structuredContent"]!["providerMetadata"]!["gateway"]!["cost"]);
        Assert.True(JsonNode.DeepEquals(result["structuredContent"]!["providerMetadata"]!["gateway"], result["_meta"]!["gateway"]));
        Assert.DoesNotContain("sig=secret", result.ToJsonString());

        using var http = await host.PostAsync("/api/images", $$"""{"model":"{{model}}","prompt":"Hello","n":1}""",
            ("x-blackforestlabs-key", "bfl-key"));
        var apiOutput = (await ReadAsync(http)).AsObject();
        Assert.Equal($"data:image/jpeg;base64,{Jpeg}", (string?)apiOutput["images"]![0]);
        apiOutput.Remove("images");
        // Requests run separately and have different server timestamps.
        var structured = result["structuredContent"]!.DeepClone();
        structured["response"]!["timestamp"] = apiOutput["response"]!["timestamp"]!.DeepClone();
        Assert.True(JsonNode.DeepEquals(apiOutput, structured), structured.ToJsonString());
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("\"0.004\"", "0.004")]
    [InlineData("{}", null)]
    public async Task Image_cost_uses_the_same_numeric_shape_for_openrouter_including_zero(string reported, string? expected)
    {
        const string model = "openrouter/vendor/image";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/api/v1/images", request.Path);
            return FixtureHost.Json($$"""
                {"created":1,"data":[{"b64_json":"{{Png}}"}],"usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3,"cost":{{reported}}} }
                """);
        }, media: true, configureHost: AddGatewayMcp, configureApp: MapGatewayMcp);
        using var called = await SendAsync(host.Client, "/ai-images", "tools/call", ImagesTool, model, bearer: "router-key");
        var result = (await ReadAsync(called))["result"]!;
        AssertImage(result, "image/png", Png);
        var details = result["structuredContent"]!;
        Assert.Equal(3, (int?)details["usage"]!["totalTokens"]);
        Assert.Equal(3, (int?)details["providerMetadata"]!["openrouter"]!["usage"]!["total_tokens"]);
        var cost = details["providerMetadata"]?["gateway"]?["cost"];
        if (expected is null)
        {
            Assert.Null(cost);
            Assert.Null(result["_meta"]?["gateway"]);
        }
        else
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), cost));
            Assert.True(JsonNode.DeepEquals(cost, result["_meta"]!["gateway"]!["cost"]));
        }
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("aGVsbG8=")]
    public async Task Invalid_image_output_is_an_mcp_tool_error_without_raw_payloads(string data)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"{{data}}"}]}"""),
            configureHost: AddGatewayMcp, configureApp: MapGatewayMcp);
        using var called = await SendAsync(host.Client, "/ai-images", "tools/call", ImagesTool, "openai/gpt-image-1", bearer: "openai-key");
        var result = (await ReadAsync(called))["result"]!;
        Assert.True((bool?)result["isError"]);
        Assert.Null(result["structuredContent"]);
        Assert.Null(result["_meta"]?["gateway"]);
        Assert.Equal("text", (string?)Assert.Single(result["content"]!.AsArray())!["type"]);
        Assert.DoesNotContain(data, result.ToJsonString());
    }

    [Fact]
    public async Task Url_only_image_is_an_mcp_resource_link_and_is_not_fetched()
    {
        const string url = "https://assets.example.test/generated.png";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/images/generations", request.Path);
            return FixtureHost.Json($$"""{"created":1,"data":[{"url":"{{url}}"}]}""");
        }, nscaleDigitalOceanSpeechify: true, configureHost: AddGatewayMcp, configureApp: MapGatewayMcp);
        using var called = await SendAsync(host.Client, "/ai-images", "tools/call", ImagesTool,
            "digitalocean/black-forest-labs/FLUX.1-schnell", bearer: "digitalocean-key");
        var result = (await ReadAsync(called))["result"]!;
        var resource = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("resource_link", (string?)resource["type"]);
        Assert.Equal(url, (string?)resource["uri"]);
        Assert.Equal("image/png", (string?)resource["mimeType"]);
        Assert.DoesNotContain(url, result["structuredContent"]!.ToJsonString());
        Assert.Single(host.Requests);
    }

    private static void AssertImage(JsonNode result, string mime, string data)
    {
        Assert.NotEqual(true, (bool?)result["isError"]);
        var image = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("image", (string?)image["type"]);
        Assert.Equal(mime, (string?)image["mimeType"]);
        Assert.Equal(data, (string?)image["data"]);
        var structured = result["structuredContent"]!.AsObject();
        Assert.False(structured.ContainsKey("images"));
        Assert.False(structured.ContainsKey("data"));
        Assert.DoesNotContain(data, structured.ToJsonString());
    }

    private static void AddGatewayMcp(WebApplicationBuilder builder) => builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true);

    private static void MapGatewayMcp(WebApplication app)
    {
        app.UseCors();
        app.MapStreaikGatewayMcp();
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string method, string? tool = null, string? model = null,
        string? bearer = null, object? arguments = null)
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
            parameters["arguments"] = arguments ?? new { model, prompt = "Hello" };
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
