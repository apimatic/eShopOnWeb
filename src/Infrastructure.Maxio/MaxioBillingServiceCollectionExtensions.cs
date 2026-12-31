using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing on Maxio Advanced Billing. The host must also register an <see cref="IBillingClaimStore"/>.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // The client is a singleton built from these settings once: a rotated key needs a restart.
        // The callback runs on first use, after the settings above were validated.
        services.AddMaxioAdvancedBillingClient(options =>
                ConfigureClient(options, configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()!))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client keeps its connections for the life of the process; recycle them so DNS changes are noticed.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new SubscriptionTimings());
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddHostedService<BillingSettlementWorker>();

        return services;
    }

    private static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio's convention: the API key is the username, the password is a literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        // No setting selects a region: a site hosted elsewhere is reached through Maxio:BaseUrl.
        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        // Per attempt; SubscriptionTimings bounds a whole use case. Creates turn retries off per call.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
