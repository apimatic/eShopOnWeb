using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing. The host will not start when the "Maxio" section is incomplete.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new BillingTimings());

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first used: a rotated key needs a restart.
                var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client is a singleton that never rotates its handler, so the pool has to recycle connections itself.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IShopperContactService, IdentityShopperContactService>();
        services.AddScoped<ClaimedBillingWriter>();
        services.AddScoped<BillingClaimSweeper>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    private static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio's basic auth is the API key as user name and the constant "x" as password.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        // Sites outside the US region are reached by setting Maxio:BaseUrl.
        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        // Defaults for reads. Writes override both per call: they are never sent twice.
        options.Timeout = TimeSpan.FromSeconds(8);
        options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
