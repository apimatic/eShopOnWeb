using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Dependency injection registration for the Maxio (Advanced Billing) subscription integration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio settings binder (bound from the "Maxio" configuration section),
    /// the HttpClient used for Maxio API calls, and <see cref="IMaxioBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.ConfigSectionName));

        services.AddHttpClient(MaxioHttpClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddSingleton<MaxioHttpClient>();
        services.AddSingleton<IMaxioBillingService, MaxioBillingService>();

        return services;
    }
}