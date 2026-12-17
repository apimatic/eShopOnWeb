using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public static class MaxioBillingRegistration
{
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.BaseUrl) || !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is not configured and Maxio:BaseUrl is not set.")
            .Validate(settings => IsValidEnvironment(settings.Environment), "Maxio:Environment must be Us or Eu.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    private static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        var environment = ParseEnvironment(settings.Environment);
        options.Environment = environment;
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey ?? string.Empty,
            Password = "x"
        };
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Logging = new LoggingOptions
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false
        };

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        }
        else
        {
            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain ?? string.Empty;
            }
        }
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            string.Equals(value.Trim(), "Eu", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        return ServerEnvironment.Us;
    }

    private static bool IsValidEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        return string.Equals(trimmed, "Us", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Eu", StringComparison.OrdinalIgnoreCase);
    }
}
