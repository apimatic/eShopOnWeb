using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioBillingRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingOptions>()
            .Bind(configuration.GetSection(MaxioBillingOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ApiKey), "Maxio:ApiKey must be configured.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.Subdomain), "Maxio:Subdomain must be configured.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.ProductFamilyHandle), "Maxio:ProductFamilyHandle must be configured.")
            .Validate(options => options.BaseUrl is null || Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _), "Maxio:BaseUrl must be an absolute URL when configured.")
            .ValidateOnStart();

        var environmentName = configuration["MAXIO_ENVIRONMENT"];
        var serverEnvironment = environmentName?.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be configured as US or EU.")
        };

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = configuration.GetSection(MaxioBillingOptions.SectionName).Get<MaxioBillingOptions>()
                ?? new MaxioBillingOptions();

            options.Environment = serverEnvironment;
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey,
                Password = "x"
            };
            options.Timeout = TimeSpan.FromSeconds(8);
            options.Retry = RetryOptions.Disabled();
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false
            };

            if (serverEnvironment == ServerEnvironment.Us)
            {
                if (settings.BaseUrl is null)
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }
            else if (settings.BaseUrl is null)
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
            else
            {
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioSubscriptionBillingService>();
        return services;
    }
}
