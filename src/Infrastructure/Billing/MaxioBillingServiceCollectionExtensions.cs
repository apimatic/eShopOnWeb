using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Adds subscription billing backed by Maxio Advanced Billing, configured from the "Maxio" section.
    /// The host refuses to start when that section is incomplete. A changed setting takes effect on restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs when the client is first resolved, by which time the settings have been validated.
                var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>()!;

                // For HTTP Basic, Maxio takes the API key as the user name and a literal "x" as the password.
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = ServerEnvironment.Us;

                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }

                // Per attempt. SubscriptionBillingService bounds the whole operation.
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

                // options.Logging stays at its defaults: bodies and headers off. Customer bodies carry personal data.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives as long as the process; without this a DNS change would never be noticed.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BillingClaimStore>();
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<IUserEmailLookup, IdentityUserEmailLookup>();
        services.AddScoped<SubscriptionBillingService>();
        services.AddScoped<ISubscriptionBillingService>(sp => sp.GetRequiredService<SubscriptionBillingService>());
        services.AddHostedService<BillingClaimSweeper>();

        return services;
    }
}
