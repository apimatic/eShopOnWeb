using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing gateway. Settings are validated on first use rather than at startup,
    /// so the rest of the application keeps working where billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddTransient<MaxioRetryHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            // Maxio serves at most 4 concurrent API calls per site and throttles anything above.
            // Redirects are not followed: the API does not use them.
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { MaxConnectionsPerServer = 4, AllowAutoRedirect = false })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            .RedactLoggedHeaders(new[] { "Authorization" });

        return services;
    }
}
