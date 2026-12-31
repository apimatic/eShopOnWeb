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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing on Maxio Advanced Billing. Separate from <see cref="Dependencies"/> because
    /// only the host that exposes billing needs, and must be configured with, Maxio credentials.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();

        // The callback runs once, when the client is first resolved, by which time the settings are validated.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton, so the pool has to be what notices DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<IShopperDirectory, IdentityShopperDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio's basic auth takes the API key as the user name; the password is the documented constant "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
        options.Environment = ServerEnvironment.Us;

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain;
            options.Server.Ebb.Us.Site = settings.Subdomain;
        }
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        // Per attempt, and one retry: together with the service's read budget this keeps requests interactive.
        // Writes override both on the call.
        options.Timeout = TimeSpan.FromSeconds(5);
        options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
