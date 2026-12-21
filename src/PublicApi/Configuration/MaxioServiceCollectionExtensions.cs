using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Configuration;

/// <summary>
/// Registers the Maxio billing integration. Settings come only from the "Maxio"
/// configuration section (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl); the
/// environment variables are a fallback for values not present in configuration.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .PostConfigure(settings =>
            {
                settings.ApiKey = FirstConfigured(settings.ApiKey, Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
                settings.Subdomain = FirstConfigured(settings.Subdomain, Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
                settings.ProductFamilyHandle = FirstConfigured(settings.ProductFamilyHandle, Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
                settings.Region = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
            });

        services.AddHttpClient<IMaxioApiClient, MaxioApiClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }

    private static string? FirstConfigured(string? configured, string? fromEnvironment) =>
        string.IsNullOrWhiteSpace(configured) ? fromEnvironment : configured;
}
