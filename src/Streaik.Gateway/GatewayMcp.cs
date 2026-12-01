using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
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
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Responses;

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
        services.AddCors(options => options.AddPolicy(GatewayMcpCors, policy =>
        {
            if (headerAuth) policy.AllowAnyOrigin();
            else policy.WithOrigins(configuration.GetSection("Mcp:BrowserOrigins").Get<string[]>() ?? []);
            policy.WithMethods("GET", "POST").AllowAnyHeader().WithExposedHeaders("Mcp-Protocol-Version", "WWW-Authenticate");
        }));
        return services;
    }

    public static void MapStreaikGatewayMcp(this WebApplication app, string? authorizationPolicy = null, bool advertiseEntraBearer = false)
    {
        const string version = "1.0.0";
        foreach (var (id, title, description, method) in McpServices)
        {
            var tool = McpServerTool.Create(typeof(StreaikGateway).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!);
            var path = $"/mcp/{id}";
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
    [McpServerTool(Name = "ai_images_generate", Title = "Generate image", ReadOnly = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(OpenAIImagesResponse))]
    private static Task<CallToolResult> GenerateImage(IServiceProvider services, CancellationToken ct,
        [Description("Provider-prefixed image model ID.")] string model, string prompt, string? size = null) =>
        ExecuteMcpAsync(services, model, prompt, null, new { model, prompt, size, n = 1 }, ImageGenerationAsync, Protocol.Chat, ct);

    private static object[] ChatMessages(string prompt, string? instructions = null)
        => string.IsNullOrWhiteSpace(instructions) ? [new { role = "user", content = prompt }]
            : [new { role = "system", content = instructions }, new { role = "user", content = prompt }];

    private static bool IsAnthropicModel(string? model) => model?.TrimStart().StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase) == true;
    private static int? InferenceLimit(string model, int? limit) => limit ?? (IsAnthropicModel(model) ? DefaultMcpMaxTokens : null);

    private static async Task<CallToolResult> ExecuteMcpAsync<T>(IServiceProvider services, string model, string prompt, int? maxOutputTokens,
        T body, Func<HttpContext, Task> execute, Protocol protocol, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt) || maxOutputTokens is <= 0)
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "Provide a model, a prompt, and a positive token limit if specified." }] };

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
            ? new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = output.GetRawText() }] }
            : new CallToolResult { StructuredContent = output.Clone() };
    }

    private static readonly JsonSerializerOptions McpRequestJson = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
