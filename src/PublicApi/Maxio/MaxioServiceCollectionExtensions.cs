using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Maps the sandbox environment variables onto the required <c>Maxio:</c> configuration
    /// keys, then registers and validates the Maxio client and subscription services.
    /// Environment values are held in configuration only; no credential is written to disk.
    /// </summary>
    public static IServiceCollection AddMaxio(this IServiceCollection services, IConfiguration configuration)
    {
        Map(configuration, "MAXIO_API_KEY", "Maxio:ApiKey");
        Map(configuration, "MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        Map(configuration, "MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");
        Map(configuration, "MAXIO_BASE_URL", "Maxio:BaseUrl");

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddHttpClient<IMaxioClient, MaxioClient>((serviceProvider, httpClient) =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            httpClient.BaseAddress = MaxioClient.CreateBaseAddress(settings);
        });

        services.AddSingleton<KeyedAsyncLock>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static void Map(IConfiguration configuration, string environmentName, string configurationKey)
    {
        var value = Environment.GetEnvironmentVariable(environmentName);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[configurationKey] = value;
        }
    }
}
