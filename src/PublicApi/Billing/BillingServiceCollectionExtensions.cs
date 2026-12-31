using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing with Maxio Advanced Billing. The host does not start when the
    /// <c>Maxio</c> settings are incomplete.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => o.HasAddress, "Configure Maxio:Subdomain (or Maxio:BaseUrl).")
            .Validate(o => o.HasUsableBaseUrl, "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs on first resolution, after all configuration sources are in place.
                var settings = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()!;

                // Maxio takes the API key as the user name and ignores the password.
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }

                options.Timeout = TimeSpan.FromSeconds(10);
                options.Retry = new RetryOptions { MaxRetries = 2 };
            })
            // The SDK client is a singleton, so connections are recycled here to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SubscriptionLocks>();
        services.AddSingleton<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
