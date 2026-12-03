using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;
using Streaik.Providers;
using Streaik.Providers.Copilot;

namespace Streaik.Gateway.AzureAuth;

internal sealed class EntraCopilotDelegation(IHttpContextAccessor context, ITokenAcquisition tokens, IDataProtectionProvider keys) : ICopilotDelegation
{
    private static readonly string[] Scopes = ["Sites.Read.All", "Mail.Read", "People.Read.All",
        "OnlineMeetingTranscript.Read.All", "Chat.Read", "ChannelMessage.Read.All", "ExternalItem.Read.All"];

    public async Task<string> GetGraphTokenAsync(CancellationToken ct)
    {
        var (user, _, _) = Caller();
        try
        {
            // Microsoft.Identity.Web uses the validated gateway JWT as the OBO assertion, not a client-credentials grant.
            var token = await tokens.GetAccessTokenForUserAsync(Scopes, authenticationScheme: JwtBearerDefaults.AuthenticationScheme,
                user: user, tokenAcquisitionOptions: new() { CancellationToken = ct });
            return !string.IsNullOrWhiteSpace(token) ? token : throw ConsentRequired();
        }
        catch (MicrosoftIdentityWebChallengeUserException) { throw ConsentRequired(); }
        catch (MsalUiRequiredException) { throw ConsentRequired(); }
        catch (MsalException) { throw new ProviderRequestException("Microsoft Graph delegated authentication is unavailable.", 502); }
    }

    public string ProtectConversation(string state) => Protector().Protect(state);

    public string UnprotectConversation(string reference)
    {
        var protector = Protector();
        try { return protector.Unprotect(reference); }
        catch (Exception error) when (error is CryptographicException or FormatException)
        { throw new ProviderRequestException("Invalid Microsoft 365 Copilot continuation reference."); }
    }

    private IDataProtector Protector()
    {
        var (_, tenant, subject) = Caller();
        return keys.CreateProtector("Streaik.Copilot.Conversation.v1", tenant, subject);
    }

    private (ClaimsPrincipal User, string Tenant, string Subject) Caller()
    {
        var user = context.HttpContext?.User;
        var scope = user?.FindFirstValue("scp") ?? user?.FindFirstValue("http://schemas.microsoft.com/identity/claims/scope");
        var tenant = user?.FindFirstValue("tid") ?? user?.FindFirstValue("http://schemas.microsoft.com/identity/claims/tenantid");
        var subject = user?.FindFirstValue("oid") ?? user?.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier");
        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(scope)
            || !Guid.TryParse(tenant, out var tenantId) || !Guid.TryParse(subject, out var objectId))
            throw new ProviderRequestException("Microsoft 365 Copilot requires a delegated Entra work or school account.", 403);
        return (user, tenantId.ToString("D"), objectId.ToString("D"));
    }

    private static ProviderRequestException ConsentRequired() => new("Microsoft 365 Copilot requires consent for the delegated Microsoft Graph permissions.", 403);
}
