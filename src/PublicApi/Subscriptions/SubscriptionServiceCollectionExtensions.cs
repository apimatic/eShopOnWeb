using System;
using System.Net.Http;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SubscriptionRoutes = Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthorization(options => options.AddPolicy(SubscriptionRoutes.Policy, policy => policy
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().RequireClaim(ClaimTypes.NameIdentifier)
            // The repo's public demo signing key must never authorize a billing action.
            .RequireAssertion(context => context.Resource is HttpContext request
                && request.RequestServices.GetRequiredService<JwtSigningKey>().IsPrivate)));

        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection("Maxio"));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<EnrollmentReservations>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                client.BaseAddress = provider.GetRequiredService<IOptions<MaxioOptions>>().Value.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(15);
                client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers(); // Reference lookups put customer identifiers in URLs.
        return services;
    }
}
