using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing on Maxio, configured by the <c>Maxio</c> section. The host refuses to start when
    /// that section is unusable, so only hosts that serve subscriptions should call this.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        // The callback runs when the client is first resolved, by which time every configuration source is loaded.
        // The client keeps what it read: a rotated key takes effect on restart.
        services.AddMaxioAdvancedBillingClient(options =>
                Configure(options, configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>()!))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),   // the client is a singleton; keeps DNS fresh
                AllowAutoRedirect = false,                            // a redirect could send a write twice
                UseCookies = false
            });

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the user name and the fixed password "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        // "Us" only selects which address template applies. A site hosted elsewhere is reached through Maxio:BaseUrl.
        options.Environment = ServerEnvironment.Us;
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }
        else
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        // Per attempt, for reads. Writes override both on the call: see MaxioBillingGateway.
        options.Timeout = TimeSpan.FromSeconds(8);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Requests carry the shopper's name and email address, so bodies and headers must stay out of the logs.
        options.Logging = new LoggingOptions
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false
        };
    }
}
