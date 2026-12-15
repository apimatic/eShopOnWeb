using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, MaxioSettings settings)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(settings);
        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey ?? string.Empty,
                Password = "x"
            };

            options.Environment = ParseEnvironment(settings.Environment);
            options.Timeout = TimeSpan.FromSeconds(15);
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                Delay = TimeSpan.FromSeconds(1)
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ServerEnvironment.Us;
        }

        if (string.Equals(value, "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        if (string.Equals(value, "US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        throw new InvalidOperationException(
            "Maxio:Environment must be 'US' or 'EU'. Set it through user-secrets or the MAXIO_ENVIRONMENT environment variable.");
    }
}
