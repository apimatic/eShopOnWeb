using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers the Maxio client and the billing gateway. Fails fast on missing settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' is missing or blank.");

        var environment = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'US' or 'EU'.")
        };

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (baseUrl != null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(20);
            options.Retry = new RetryOptions { MaxRetries = 2 };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioGateway>();
        return services;
    }
}
