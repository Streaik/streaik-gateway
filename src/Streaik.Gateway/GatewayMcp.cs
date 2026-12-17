using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.ChatCompletions.Models;
using Streaik.Mcp.Hosting;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Telemetry.Mcp;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const string GatewayMcpCors = "StreaikGatewayMcp";
    private const int DefaultMcpMaxTokens = 1024;
    private static readonly (string Id, string Title, string Description, string Method)[] McpServices =
    [
        ("ai-responses", "AI Responses", "Execute an AI request using the Responses endpoint.", nameof(ExecuteResponse)),
        ("ai-chatcompletions", "AI Chat Completions", "Execute an AI request using the Chat Completions endpoint.", nameof(ExecuteChat)),
        ("ai-messages", "AI Messages", "Execute an AI request using the Messages endpoint.", nameof(ExecuteMessage)),
        ("ai-images", "AI Images", "Generate an image using the Images endpoint.", nameof(GenerateImage)),
    ];

    public static IServiceCollection AddStreaikGatewayMcp(this IServiceCollection services, IConfiguration configuration, bool headerAuth = false)
    {
        services.AddHttpContextAccessor();
        services.AddStreaikMcpTransport();
        services.AddStreaikMcpBrowserCors(GatewayMcpCors,
            headerAuth ? [] : configuration.GetSection("Mcp:BrowserOrigins").Get<string[]>() ?? [], allowAnyOrigin: headerAuth);
        return services;
    }

    public static void MapStreaikGatewayMcp(this WebApplication app, string? authorizationPolicy = null, bool advertiseEntraBearer = false)
    {
        const string version = "1.0.0";
        foreach (var (id, title, description, method) in McpServices)
        {
            var tool = McpServerTool.Create(typeof(StreaikGateway).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!,
                options: method == nameof(GenerateImage) ? new() { UseStructuredContent = true, OutputSchema = McpImageOutputSchema } : null);
            var path = $"/{id}";
            var server = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            {
                ["$schema"] = McpDiscovery.ServerSchema,
                ["name"] = id,
                ["title"] = title,
                ["description"] = description,
                ["version"] = version,
                ["remotes"] = new[] { new { type = "streamable-http", headers = new[] { GatewayCredentialDeclaration } } },
            });
            app.MapStreaikMcpTransport(path, server, session =>
            {
                session.ServerInfo = new Implementation { Name = id, Title = title, Description = description, Version = version };
                session.ToolCollection = new McpServerPrimitiveCollection<McpServerTool> { tool };
            }, authorizationPolicy, GatewayMcpCors);
        }
        if (authorizationPolicy is not null) app.MapStreaikTelemetryMcp(authorizationPolicy, GatewayMcpCors);
        app.MapStreaikMcpDiscovery(advertiseEntraBearer ? authorizationPolicy : null);
    }

    private static object GatewayCredentialDeclaration => new
    {
        name = "Authorization", description = "Bearer API key for the provider in the selected model ID.", isRequired = true,
        value = "Bearer {provider_api_key}", variables = new
        {
            provider_api_key = new { description = "Your AI provider API key", isRequired = true, isSecret = true, format = "string" },
        },
    };

    [Description("Send a prompt through the Gateway Responses endpoint.")]
    [McpServerTool(Name = "ai_responses_execute", Title = "AI Responses", ReadOnly = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(ResponseResult))]
    private static Task<CallToolResult> ExecuteResponse(IServiceProvider services, CancellationToken ct,
        [Description("Provider-prefixed model ID.")] string model, string prompt, string? instructions = null, int? maxOutputTokens = null) =>
        ExecuteMcpAsync(services, model, prompt, maxOutputTokens, new { model, input = prompt, instructions, max_output_tokens = InferenceLimit(model, maxOutputTokens) },
            ResponsesAsync, Protocol.Responses, ct);

    [Description("Send a prompt through the Gateway Chat Completions endpoint.")]
    [McpServerTool(Name = "ai_chat_completions_execute", Title = "AI Chat Completions", ReadOnly = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(ChatCompletion))]
    private static Task<CallToolResult> ExecuteChat(IServiceProvider services, CancellationToken ct,
        [Description("Provider-prefixed model ID.")] string model, string prompt, string? instructions = null, int? maxOutputTokens = null) =>
        ExecuteMcpAsync(services, model, prompt, maxOutputTokens, new { model, messages = ChatMessages(prompt, instructions), max_tokens = InferenceLimit(model, maxOutputTokens) },
            ChatAsync, Protocol.Chat, ct);

    [Description("Send a prompt through the Gateway Messages endpoint.")]
    [McpServerTool(Name = "ai_messages_execute", Title = "AI Messages", ReadOnly = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(MessagesResponse))]
    private static Task<CallToolResult> ExecuteMessage(IServiceProvider services, CancellationToken ct,
        [Description("Provider-prefixed model ID.")] string model, string prompt, string? instructions = null, int? maxOutputTokens = null) =>
        ExecuteMcpAsync(services, model, prompt, maxOutputTokens, new { model, messages = ChatMessages(prompt), system = instructions, max_tokens = maxOutputTokens ?? DefaultMcpMaxTokens },
            MessagesAsync, Protocol.Messages, ct);

    [Description("Generate one image through the Gateway Images endpoint.")]
    [McpServerTool(Name = "ai_images_generate", Title = "Generate image", ReadOnly = true, OpenWorld = true, UseStructuredContent = true)]
    private static Task<CallToolResult> GenerateImage(IServiceProvider services, CancellationToken ct,
        [Description("Provider-prefixed image model ID.")] string model, string prompt, string? size = null) =>
        ExecuteMcpAsync(services, model, prompt, null, new ImageRequest { Model = model, Prompt = prompt, Size = size, N = 1 },
            VercelImagesAsync, Protocol.Chat, ct, ToMcpImageResult);

    private static readonly JsonElement McpImageOutputSchema = CreateMcpImageOutputSchema();

    private static JsonElement CreateMcpImageOutputSchema()
    {
        var schema = JsonSerializerOptions.Web.GetJsonSchemaAsNode(typeof(ImageResponse),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });
        schema["properties"]!.AsObject().Remove("images");
        if (schema["required"] is JsonArray required && required.FirstOrDefault(p => (string?)p == "images") is { } images)
            required.Remove(images);
        return JsonSerializer.SerializeToElement(schema);
    }

    private static CallToolResult ToMcpImageResult(JsonElement output)
    {
        if (!output.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array || images.GetArrayLength() == 0)
            return McpToolError("The image provider did not return any images.");

        var content = new List<ContentBlock>(images.GetArrayLength());
        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.String || McpImageContent(image.GetString()!, content.Count + 1) is not { } block)
                return McpToolError("The image provider returned an invalid or unsupported image.");
            content.Add(block);
        }

        var details = JsonObject.Create(output)!;
        details.Remove("images");
        var gateway = (details["providerMetadata"] as JsonObject)?["gateway"] as JsonObject;
        var cost = gateway?["cost"];
        return new CallToolResult
        {
            Content = content,
            StructuredContent = JsonSerializer.SerializeToElement(details),
            Meta = cost is null ? null : new JsonObject { ["gateway"] = new JsonObject { ["cost"] = cost.DeepClone() } },
        };
    }

    private static ContentBlock? McpImageContent(string image, int index)
    {
        // Preserve the SDK's URL-only delivery without making a new gateway-side fetch.
        if (image.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0)
        {
            var media = GatewayFileArtifacts.MediaType(uri.AbsolutePath);
            return new ResourceLinkBlock { Uri = uri.AbsoluteUri, Name = $"Generated image {index}",
                MimeType = media.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? media : null };
        }

        var data = image.AsSpan();
        string? declaredMime = null;
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma < 12 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
            var media = data[5..(comma - 7)];
            var parameters = media.IndexOf(';');
            declaredMime = (parameters < 0 ? media : media[..parameters]).ToString().ToLowerInvariant();
            data = data[(comma + 1)..];
        }
        if (!System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0) return null;
        var bytes = new byte[length];
        if (!Convert.TryFromBase64Chars(data, bytes, out _)) return null;

        var mime = DetectMcpImageMime(bytes) ?? declaredMime;
        return mime switch
        {
            "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/avif" or "image/bmp" or "image/tiff"
                => ImageContentBlock.FromBytes(bytes, mime),
            // Treat vector markup as a file, not as an inline raster image.
            "image/svg+xml" => new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, $"urn:streaik:generated-image:{index}", mime) },
            _ => null,
        };
    }

    private static string? DetectMcpImageMime(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1..].StartsWith("PNG\r\n\u001a\n"u8) ? "image/png"
        : bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ? "image/jpeg"
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
        : bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) ? "image/webp"
        : bytes.Length >= 12 && bytes[4..].StartsWith("ftyp"u8) && (bytes[8..].StartsWith("avif"u8) || bytes[8..].StartsWith("avis"u8)) ? "image/avif"
        : bytes.StartsWith("BM"u8) ? "image/bmp"
        : bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8) ? "image/tiff"
        : null;

    private static object[] ChatMessages(string prompt, string? instructions = null)
        => string.IsNullOrWhiteSpace(instructions) ? [new { role = "user", content = prompt }]
            : [new { role = "system", content = instructions }, new { role = "user", content = prompt }];

    private static bool IsAnthropicModel(string? model) => model?.TrimStart().StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase) == true;
    private static int? InferenceLimit(string model, int? limit) => limit ?? (IsAnthropicModel(model) ? DefaultMcpMaxTokens : null);

    private static async Task<CallToolResult> ExecuteMcpAsync<T>(IServiceProvider services, string model, string prompt, int? maxOutputTokens,
        T body, Func<HttpContext, Task> execute, Protocol protocol, CancellationToken ct, Func<JsonElement, CallToolResult>? convert = null)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt) || maxOutputTokens is <= 0)
            return McpToolError("Provide a model, a prompt, and a positive token limit if specified.");

        var transport = services.GetRequiredService<IHttpContextAccessor>().HttpContext
            ?? throw new InvalidOperationException("MCP calls require a Gateway transport request.");
        // The Gateway handlers keep their validation, routing, telemetry and error contracts. Only their JSON
        // I/O is isolated from the MCP transport; no HTTP loopback request or new authentication is performed.
        using var request = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body, McpRequestJson));
        using var response = new MemoryStream();
        var context = new DefaultHttpContext
        {
            RequestServices = transport.RequestServices, User = transport.User, Items = transport.Items,
            RequestAborted = ct, TraceIdentifier = transport.TraceIdentifier,
        };
        var byok = context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials;
        if (byok && transport.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() is not null)
            throw new InvalidOperationException("Protected Gateway MCP transports cannot use header-based provider credentials.");
        if (byok)
        {
            foreach (var header in transport.Request.Headers) context.Request.Headers[header.Key] = header.Value;
        }
        if (IsAnthropicModel(model)) context.Request.Headers.TryAdd("anthropic-version", "2023-06-01");
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = JsonMediaType;
        context.Request.ContentLength = request.Length;
        context.Request.Body = request;
        context.Response.Body = response;

        var hadProvider = transport.Items.TryGetValue(GatewayHeaderAuth.ActiveProvider, out var previousProvider);
        try { await RunAsync(context, execute, protocol); }
        finally
        {
            if (hadProvider) transport.Items[GatewayHeaderAuth.ActiveProvider] = previousProvider;
            else transport.Items.Remove(GatewayHeaderAuth.ActiveProvider);
        }

        ct.ThrowIfCancellationRequested();
        response.Position = 0;
        using var result = await JsonDocument.ParseAsync(response, cancellationToken: ct);
        var output = result.RootElement;
        return context.Response.StatusCode >= 400
            ? McpToolError(output.GetRawText())
            : convert?.Invoke(output) ?? new CallToolResult { StructuredContent = output.Clone() };
    }

    private static CallToolResult McpToolError(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private static readonly JsonSerializerOptions McpRequestJson = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
