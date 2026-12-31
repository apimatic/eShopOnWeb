using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    // The API key is the Basic user name. Maxio documents this constant as the password; it is not a secret.
    private const string BasicPassword = "x";

    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The callback runs when the client is first resolved, by which time the settings have been validated.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>()!))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton, so without this it would never notice a DNS change.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<IShopperEmailLookup, ShopperEmailLookup>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddHostedService<BillingClaimSettlementService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.Environment = ServerEnvironment.Us;
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BasicPassword };

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }
        else
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        // Per attempt. SubscriptionService bounds the request as a whole.
        options.Timeout = TimeSpan.FromSeconds(8);
        // For reads. The gateway turns retries off for every write.
        options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
        // Request bodies carry names and email addresses.
        options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false };
    }
}
