using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public const string ConfigurationSectionName = "Maxio";

    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var settings = configuration.GetSection(ConfigurationSectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        ValidateSettings(settings);

        services.AddSingleton<IOptions<MaxioSettings>>(Options.Create(settings));
        services.AddScoped<IUserAccountLookup, IdentityUserAccountLookup>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                };
                options.Environment = ServerEnvironment.Us;
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Logging = new LoggingOptions
                {
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        return services;
    }

    private static void ValidateSettings(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it via environment variable, user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it via environment variable, user-secrets, or your secret store before starting the app, or set Maxio:BaseUrl.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it via environment variable, user-secrets, or your secret store before starting the app.");
        }
    }
}
