using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Web;
using Streaik.Providers.Copilot;

namespace Streaik.Gateway.AzureAuth;

internal static class EntraGatewayAuth
{
    public const string Access = "Streaik.Access";

    public static void Add(
        IServiceCollection services,
        IConfigurationSection entra,
        bool enableCopilot = false)
    {
        var identity = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApi(entra);
        if (enableCopilot)
        {
            identity.EnableTokenAcquisitionToCallDownstreamApi().AddInMemoryTokenCaches();
            services.AddHttpContextAccessor();
            services.AddDataProtection();
            services.AddScoped<ICopilotDelegation, EntraCopilotDelegation>();
            services.AddCopilot();
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(Access, policy =>
                policy.RequireAuthenticatedUser());
    }
}
