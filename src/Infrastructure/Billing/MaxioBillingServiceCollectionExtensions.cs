using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>The API key is the user name; Maxio documents this fixed value as the password. It is not a secret.</summary>
    private const string BASIC_AUTH_PASSWORD = "x";

    /// <summary>Adds subscription billing. The host refuses to start when the settings are incomplete.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs when the client is first resolved, so configuration sources added after this call count too.
                var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = BASIC_AUTH_PASSWORD };
                options.Environment = ServerEnvironment.Us;
                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.Site = settings.Subdomain ?? "";
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }

                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; SubscriptionService bounds the whole request
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK keeps one HttpClient for the life of the process; recycling connections picks up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
