using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingExtensions
{
    // Maxio authenticates with the API key as user name and this fixed password. It is not a secret.
    private const string BasicAuthPassword = "x";

    /// <summary>
    /// Registers subscription billing with Maxio Advanced Billing behind it. Kept out of
    /// <see cref="Dependencies"/> because hosts that do not offer subscriptions need no Maxio settings.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            // Runs when the client is first resolved, so it sees the host's complete configuration.
            Configure(options, configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings()))
            // The client is a singleton that keeps its handler, so connections must be recycled to notice DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new BillingTimings());
        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddHostedService<BillingClaimSweeper>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? string.Empty, Password = BasicAuthPassword };

        options.Environment = ServerEnvironment.Us;
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
        }
        else
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        // Per attempt. These govern reads; the gateway gives each write its own, without retries.
        options.Timeout = TimeSpan.FromSeconds(8);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
