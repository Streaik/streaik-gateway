using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Streaik.Providers;

namespace Streaik.Gateway;

public static class StreaikReferences
{
    // Configure a shared key ring and application name in a multi-instance host.
    public static IServiceCollection AddStreaikReferences(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName("Streaik.Gateway");
        services.AddSingleton(new ReferencesEnabled());
        services.AddHttpContextAccessor();
        services.TryAddScoped<IBrowserUseSessionReceipts, BrowserUseSessionReceipts>();
        services.TryAddScoped<IPloriSessionReceipts, PloriSessionReceipts>();
        services.TryAddScoped<IEverrunsSessionReceipts, EverrunsSessionReceipts>();
        services.TryAddScoped<IT0SessionReceipts, T0SessionReceipts>();
        services.TryAddScoped<ISessionAgentReceipts, SessionAgentReceipts>();
        services.TryAddScoped<IM8tesCaller, M8tesCaller>();
        return services;
    }
}

internal sealed class ReferencesEnabled;

internal sealed class M8tesCaller(IHttpContextAccessor accessor) : IM8tesCaller
{
    public bool OwnsProviderKey => accessor.HttpContext?.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials;

    public string? EndUserId
    {
        get
        {
            if (OwnsProviderKey || accessor.HttpContext?.User is not { Identity.IsAuthenticated: true } user) return null;
            var subject = user.FindFirstValue("oid") ?? user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(subject)) return null;
            var owner = user.FindFirstValue("tid") ?? user.FindFirstValue("iss");
            return string.IsNullOrWhiteSpace(owner) ? subject : $"{owner}:{subject}";
        }
    }
}

internal sealed class T0SessionReceipts(IHttpContextAccessor accessor) : IT0SessionReceipts
{
    public void EnsureAvailable() => _ = References();
    public string Write(T0Session session) => References().Protect(session, historical: true);
    public T0Session Read(string token)
    {
        try { return References().Read<T0Session>(token, historical: true); }
        catch (ContractException) { throw new ProviderRequestException("Invalid or unavailable T0 session receipt.", 403); }
    }

    private GatewayReferences References() => accessor.HttpContext is { } context
        ? new(new GatewayCall(context, "t0/session", activateProvider: false), "t0-session")
        : throw new ProviderRequestException("T0 session protection requires an active gateway request.", 501);
}

internal sealed class SessionAgentReceipts(IHttpContextAccessor accessor) : ISessionAgentReceipts
{
    public void EnsureAvailable(string provider) => _ = References(provider);
    public string CallerScope(string provider) => GatewayReferences.CallerBinding(Call(provider));
    public string Write(string provider, SessionAgentReference reference) => References(provider).Protect(reference, historical: true);
    public SessionAgentReference Read(string provider, string token)
    {
        try { return References(provider).Read<SessionAgentReference>(token, historical: true); }
        catch (ContractException) { throw new ProviderRequestException("Invalid or unavailable agent session receipt.", 403); }
    }

    private GatewayReferences References(string provider) => new(Call(provider), provider + "-session");

    private GatewayCall Call(string provider) => accessor.HttpContext is { } context
        ? new(context, provider + "/agent", activateProvider: false)
        : throw new ProviderRequestException("Agent session protection requires an active gateway request.", 501);
}

internal sealed class EverrunsSessionReceipts(IHttpContextAccessor accessor) : IEverrunsSessionReceipts
{
    public void EnsureAvailable() => _ = References();
    public string Write(EverrunsSession session) => References().Protect(session, historical: true);
    public EverrunsSession Read(string token)
    {
        try { return References().Read<EverrunsSession>(token, historical: true); }
        catch (ContractException) { throw new ProviderRequestException("Invalid or unavailable Everruns session receipt.", 403); }
    }

    private GatewayReferences References() => accessor.HttpContext is { } context
        ? new(new GatewayCall(context, "everruns/session", activateProvider: false), "everruns-session")
        : throw new ProviderRequestException("Everruns session protection requires an active gateway request.", 501);
}

internal sealed class PloriSessionReceipts(IHttpContextAccessor accessor) : IPloriSessionReceipts
{
    public void EnsureAvailable() => _ = References();

    public string Write(PloriSession session) => References().Protect(session, historical: true);

    public PloriSession Read(string token)
    {
        try { return References().Read<PloriSession>(token, historical: true); }
        catch (ContractException) { throw new ProviderRequestException("Invalid or unavailable Plori session receipt.", 403); }
    }

    private GatewayReferences References() => accessor.HttpContext is { } context
        ? new(new GatewayCall(context, "plori/session", activateProvider: false), "plori-session")
        : throw new ProviderRequestException("Plori session protection requires an active gateway request.", 501);
}

internal sealed class BrowserUseSessionReceipts(IHttpContextAccessor accessor) : IBrowserUseSessionReceipts
{
    public string? Write(BrowserUseSession session)
        => References()?.Protect(session, historical: true);

    public BrowserUseSession Read(string token)
    {
        try { return References()?.Read<BrowserUseSession>(token, historical: true) ?? throw new ContractException("References unavailable.", 403); }
        catch (ContractException) { throw new ProviderRequestException("Invalid or unavailable Browser Use session receipt.", 403); }
    }

    private GatewayReferences? References()
    {
        if (accessor.HttpContext is not { } context || (context.User.Identity?.IsAuthenticated != true
            && context.RequestServices.GetService<IProviderCredentials>() is not IHeaderProviderCredentials)) return null;
        return new(new GatewayCall(context, "browseruse/agent", activateProvider: false), "browseruse-session");
    }
}

internal sealed class GatewayReferences(GatewayCall call, string purpose)
{
    private readonly IDataProtector protector = (call.Context.RequestServices.GetService<IDataProtectionProvider>()
        ?? throw new ContractException("This gateway has not enabled protected references.", 501))
        .CreateProtector("Streaik.Gateway.References.v1", purpose, call.ProviderId, CallerBinding(call));

    public string Protect<T>(T payload, bool historical = false) => historical
        ? protector.Protect(JsonSerializer.Serialize(payload))
        : protector.ToTimeLimitedDataProtector().Protect(JsonSerializer.Serialize(payload), TimeSpan.FromHours(1));

    public T Read<T>(string token, bool historical = false, int maxLength = 8192) where T : class
    {
        if (token.Length == 0 || token.Length > maxLength) throw new ContractException("Invalid or expired reference.", 404);
        try { return JsonSerializer.Deserialize<T>(historical ? protector.Unprotect(token) : protector.ToTimeLimitedDataProtector().Unprotect(token)) ?? throw new JsonException(); }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException)
        { throw new ContractException("Invalid or expired reference.", 404); }
    }

    internal static string CallerBinding(GatewayCall call)
    {
        var resolver = call.Context.RequestServices.GetService<IProviderCredentials>();
        var local = call.Get<ILocalFixtureProvider>() is not null;
        var binding = "local-fixture";
        if (!local)
        {
            var key = resolver?.GetApiKey(call.ProviderId);
            if (string.IsNullOrWhiteSpace(key)) throw new ProviderCredentialException(call.ProviderId);
            binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        }
        var user = call.Context.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            var subject = user.FindFirstValue("oid") ?? user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(subject)) throw new ContractException("The caller has no stable identity.", 403);
            return JsonSerializer.Serialize(new[] { "authenticated", user.FindFirstValue("tid") ?? "", user.FindFirstValue("iss") ?? "", subject, binding });
        }
        if (local) return binding;
        if (resolver is not IHeaderProviderCredentials)
            throw new ContractException("Protected references require authenticated callers or BYOK.", 403);
        return "byok:" + binding;
    }
}
