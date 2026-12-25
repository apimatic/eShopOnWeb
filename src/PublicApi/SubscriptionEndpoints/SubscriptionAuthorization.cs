using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionAuthorization
{
    internal const string Policy = "SubscriptionShopper";

    internal static void AddSubscriptionAuthorization(this IServiceCollection services, IConfiguration configuration,
        bool isDevelopment)
    {
        var canUseBilling = isDevelopment || JwtSigningKey.HasPrivateKey(configuration);
        services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClaim(ClaimTypes.NameIdentifier)
            .RequireAssertion(_ => canUseBilling)));
    }
}
