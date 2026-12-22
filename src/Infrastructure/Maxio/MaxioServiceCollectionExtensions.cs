using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Registers the Maxio (Advanced Billing) subscription billing integration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle and the
    /// optional Maxio:BaseUrl override) and registers the Maxio billing client and subscription service.
    /// </summary>
    /// <remarks>
    /// Registration intentionally does not fail when the section is missing or incomplete: hosts that do not
    /// expose subscription endpoints keep starting normally, and calls into Maxio surface a 503 with a clear
    /// message until the configuration is supplied (see <see cref="MaxioOptions"/>).
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        if (services is null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }
}