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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioDependencies
{
    /// <summary>
    /// Registers subscription billing. The host refuses to start when a required setting is missing.
    /// Settings are read once: a rotated API key takes effect after a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Maxio:Subdomain is not configured (it is optional only when Maxio:BaseUrl is set).")
            .Validate(s => s.HasValidBaseUrl, "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            // The SDK client is a singleton over one handler, so the pool itself has to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<BillingWriteGuard>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddScoped<ISubscriberDirectory, SubscriberDirectory>();
        services.AddHostedService<BillingClaimSweeper>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the user name and a constant password.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        // Per attempt. SubscriptionService bounds the operation as a whole; writes opt out of retries.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
