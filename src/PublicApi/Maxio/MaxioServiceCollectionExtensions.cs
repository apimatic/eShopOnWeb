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
    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()
            ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it in user-secrets or configuration before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it in user-secrets or configuration before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not configured. Set it to 'US' or 'EU' before starting the app.");
        }

        var environment = ParseEnvironment(settings.Environment);

        services.AddSingleton(settings);
        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey,
                Password = "x"
            };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = new RetryOptions { MaxRetries = 2 };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
        });

        return services;
    }

    private static ServerEnvironment ParseEnvironment(string value)
    {
        if (string.Equals(value, "US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        if (string.Equals(value, "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
    }
}
