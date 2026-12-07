using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioIntegrationExtensions
{
    public static IServiceCollection AddMaxioIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is required.")
            .Validate(settings => IsKnownEnvironment(settings.Environment), "Maxio:Environment must be US or EU.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()
                    ?? throw new InvalidOperationException("The Maxio configuration section is missing.");

                options.Environment = ResolveEnvironment(settings.Environment);
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                };
                options.Timeout = TimeSpan.FromSeconds(10);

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
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<MaxioCustomerService>();
        services.AddScoped<MaxioApiService>();

        return services;
    }

    private static bool IsKnownEnvironment(string value)
        => string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    private static ServerEnvironment ResolveEnvironment(string value)
    {
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
