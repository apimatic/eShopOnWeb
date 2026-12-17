using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi;

public static class MaxioServiceCollectionExtensions
{
    public static void AddMaxioSubscriptionBilling(this IServiceCollection services, ConfigurationManager configuration)
    {
        AddEnvironmentAliases(configuration);

        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new MaxioSettings();
        ValidateSettings(settings);

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                };
                options.Server.Production.Us.Site = settings.Subdomain;

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }

                options.Timeout = TimeSpan.FromSeconds(10);
                options.Logging = new LoggingOptions
                {
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();
    }

    private static void AddEnvironmentAliases(ConfigurationManager configuration)
    {
        var aliases = new Dictionary<string, string?>();

        AddIfPresent(aliases, "Maxio:ApiKey", Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
        AddIfPresent(aliases, "Maxio:Subdomain", Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        AddIfPresent(aliases, "Maxio:ProductFamilyHandle", Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
        AddIfPresent(aliases, "Maxio:BaseUrl", Environment.GetEnvironmentVariable("MAXIO_BASE_URL"));

        if (aliases.Count > 0)
        {
            configuration.AddInMemoryCollection(aliases);
        }
    }

    private static void AddIfPresent(Dictionary<string, string?> aliases, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            aliases[key] = value;
        }
    }

    private static void ValidateSettings(MaxioSettings settings)
    {
        var missing = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            missing.Add("Maxio:ApiKey");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            missing.Add("Maxio:Subdomain");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            missing.Add("Maxio:ProductFamilyHandle");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio settings are not configured: " + string.Join(", ", missing) +
                ". Configure them via environment variables (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY), user-secrets, or configuration.");
        }
    }
}
