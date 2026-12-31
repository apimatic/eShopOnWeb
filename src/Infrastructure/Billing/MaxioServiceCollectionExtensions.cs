using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing system. Settings are validated on first use rather than at startup, so that
    /// hosts without Maxio credentials keep serving everything else.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => s.HasCredentials, "Maxio:ApiKey is required.")
            .Validate(s => s.HasProductFamily, "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.HasValidAddress, "Maxio:Subdomain must be a site subdomain, or Maxio:BaseUrl an absolute http(s) URL.");

        services.AddMemoryCache();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan; // the gateway sets one per request
            })
            .RedactLoggedHeaders(new[] { "Authorization" });

        return services;
    }
}
