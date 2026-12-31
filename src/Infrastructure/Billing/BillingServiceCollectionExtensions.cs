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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Adds recurring subscriptions, billed by Maxio. Requires the catalog database and ASP.NET Core Identity.
    /// The host refuses to start when the <c>Maxio</c> section is incomplete.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // The SDK client is a singleton that reads its options once, on first use: a changed API key needs a
        // restart. By then ValidateOnStart has vetted the settings.
        services.AddMaxioAdvancedBillingClient(options =>
                ConfigureClient(options, configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client keeps one HttpClient for its lifetime; recycling connections keeps DNS current.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new SubscriptionTimings());
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<IShopperDirectory, IdentityShopperDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey ?? string.Empty,
            Password = "x" // Maxio takes the API key as user name; the password is this constant.
        };

        options.Environment = ServerEnvironment.Us;
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
        }
        else
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        // Per attempt, for reads. The whole request is bounded by SubscriptionTimings.ReadBudget, and the two
        // creates override both values: see MaxioBillingGateway.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Request bodies carry the shopper's name and e-mail address.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}
