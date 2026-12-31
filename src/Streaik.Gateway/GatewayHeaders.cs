using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Streaik.Catalog;
using Streaik.Providers;
using Streaik.Providers.Loynd;

namespace Streaik.Gateway;

internal interface IHeaderProviderCredentials : IProviderCredentials;

public static class GatewayHeaderAuth
{
    // Opt-in: Authorization is an upstream credential here, not gateway authentication.
    public static IServiceCollection AddStreaikHeaderAuth(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddDataProtection(); // Authenticated, client-held continuation references also work in BYOK hosts.
        services.Replace(ServiceDescriptor.Scoped<IProviderCredentials, HeaderCredentials>());
        services.TryAddSingleton<IProviderRequestSettings, HeaderSettings>();
        return services;
    }

    internal static readonly object ActiveProvider = new();
    internal static readonly object BearerProvider = new();

    internal static string? ReadProviderKeyHeader(IHeaderDictionary headers, string providerId)
    {
        var values = headers[$"x-{providerId}-key"];
        if (values.Count == 0 && providerId == "ai302") values = headers["x-302ai-key"];
        return values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0]!.Trim() : null;
    }

    internal static void RequireSettings(HttpContext context, string providerId)
    {
        foreach (var name in ProviderCatalog.RequiredHeaders(providerId)) ReadSetting(context, name);
    }

    private static string ReadSetting(HttpContext? context, string name)
    {
        var values = context is null ? default : context.Request.Headers[name];
        if (values.Count == 1 && values[0]?.Trim() is { Length: > 0 and <= 256 } value
            && value.All(c => c is >= ' ' and <= '~' && c != ',')) return value;
        throw new ProviderRequestException($"Provide one non-empty '{name}' header for HeaderAuth.");
    }

    // IHttpClientFactory's client configuration uses the root provider. Only the accessor is
    // singleton; the values are read from the current request and never retained on a handler.
    private sealed class HeaderSettings(IHttpContextAccessor accessor) : IProviderRequestSettings
    {
        public string Require(string providerId, string field) => ReadSetting(accessor.HttpContext, $"X-{providerId}-{field}");
    }

    private sealed class HeaderCredentials(IHttpContextAccessor accessor) : IHeaderProviderCredentials
    {
        public string? GetApiKey(string providerId)
        {
            var context = accessor.HttpContext;
            if (context is null) return null;
            if (!context.Items.TryGetValue(BearerProvider, out var bearerProvider))
                context.Items.TryGetValue(ActiveProvider, out bearerProvider);
            if (Equals(providerId, bearerProvider)
                && AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var auth)
                && auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(auth.Parameter))
                return auth.Parameter;

            return ReadProviderKeyHeader(context.Request.Headers, providerId);
        }
    }
}

internal static class GatewayHeaders
{
    internal static IReadOnlyList<string> LoyndResponseHeaders { get; } =
        ["X-Loynd-Location", "X-Loynd-Model", "X-Loynd-Conversation"];

    internal static void ForwardLoyndResponseHeaders(HttpResponse response, HttpResponseHeaders upstream)
    {
        if (response.HasStarted) return;
        foreach (var name in LoyndResponseHeaders)
            if (upstream.TryGetValues(name, out var values)) response.Headers[name] = string.Join(", ", values);
    }

    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        { "HTTP-Referer", "OpenAI-Beta", "X-Title" };

    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "Host", "X-Api-Key",
        "Connection", "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Content-Length", "Content-Type", "Accept", "Forwarded"
    };

    public static IReadOnlyDictionary<string, string> Select(IHeaderDictionary headers, ProviderRegistration registration)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var connection = new HashSet<string>(headers.Connection.ToString().Split(',', StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        var prefix = registration.Id + "-";
        foreach (var (name, values) in headers)
        {
            if (registration.Id == CommandCodeProvider.Id)
            {
                if (name.Equals(CommandCodeProvider.Zdr, StringComparison.OrdinalIgnoreCase)
                    && (connection.Contains(name) || values.Count != 1 || values[0] != "1"))
                    throw new ContractException("Provide a single x-cmd-zdr: 1 header or omit it.");
                if (CommandCodeProvider.SessionHeaders.Contains(name, StringComparer.OrdinalIgnoreCase)
                    || name.Equals("X-Streaik-Conversation-Id", StringComparison.OrdinalIgnoreCase))
                {
                    if (connection.Contains(name) || values.Count != 1 || !CommandCodeProvider.ValidSession(values[0]))
                        throw new ContractException($"Provide a single valid {name} header.");
                    // Conversation identifiers are consumed only on text routes, never on decisions.
                    continue;
                }
            }
            if (registration.Id == TrustRouteProvider.Id && name.Equals(TrustRouteProvider.Classification, StringComparison.OrdinalIgnoreCase)
                && (connection.Contains(name) || values.Count != 1 || string.IsNullOrWhiteSpace(values[0])))
                throw new ContractException("Provide a single non-empty X-Data-Classification header.");
            // Idempotency-Key identifies a request, not a credential. Only opt-in providers receive it.
            var idempotency = name.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)
                && registration.AdditionalHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);
            if (idempotency && registration.Id is CloudRakerProvider.Id or VoiceLabProvider.Id or OpenSpeechProvider.Id or VoicelyProvider.Id or CastReaderProvider.Id
                && (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || connection.Contains(name)))
                throw new ContractException("Provide a single non-empty Idempotency-Key header.");
            var loyndStorage = registration.Id == LoyndProvider.Id && values.Count == 1
                && name.Equals(LoyndProvider.StorageKeyHeader, StringComparison.OrdinalIgnoreCase);
            var geluIsolation = registration.Id == GeluAIProvider.Id && name.Equals(GeluAIProvider.IsolationHeader, StringComparison.OrdinalIgnoreCase);
            if (geluIsolation && (connection.Contains(name) || values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 256))
                throw new ContractException("Provide a single non-empty x-prompt-cache-isolation-key of at most 256 characters.");
            if (Blocked.Contains(name) || ProviderCatalog.HeaderProvider(name) is not null
                || registration.Id == MusherProvider.Id && (name.Equals("X-Musher-Slug", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("X-Musher-Hash", StringComparison.OrdinalIgnoreCase))
                || connection.Contains(name) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || !idempotency && !loyndStorage && !geluIsolation && name.EndsWith("-key", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-token", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-secret", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-authorization", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-cookie", StringComparison.OrdinalIgnoreCase)) continue;
            var value = values.ToString();
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (registration.Id is OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id
                && OpenCodeInferenceProvider.IsSessionHeader(name)
                && (values.Count != 1 || !OpenCodeInferenceProvider.IsSessionId(value)))
                throw new ContractException($"Provide a single valid {name} header.");
            if (Common.Contains(name) || registration.AdditionalHeaders.Contains(name, StringComparer.OrdinalIgnoreCase)
                || (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || (name.Length > prefix.Length + 2 && name.StartsWith("x-" + prefix, StringComparison.OrdinalIgnoreCase)))
                result[name] = value;
        }
        return result;
    }
}
