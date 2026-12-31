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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        // Refuse to start on missing settings rather than failing on the first shopper's request.
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => o.HasBaseUrl || !string.IsNullOrWhiteSpace(o.Subdomain),
                "Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).")
            .Validate(o => o.HasValidBaseUrl, "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(client =>
            {
                // Runs once, when the client is first resolved: a rotated key needs a restart.
                var settings = section.Get<MaxioOptions>() ?? new MaxioOptions();

                client.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                client.Environment = ServerEnvironment.Us;
                if (settings.HasBaseUrl)
                {
                    client.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    client.Server.Production.Us.Site = settings.Subdomain!;
                }

                // Per attempt; the whole request is bounded by SubscriptionService.
                client.Timeout = TimeSpan.FromSeconds(10);
                client.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
            })
            // The client is a singleton, so recycle connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddScoped<SubscriberResolver>();

        return services;
    }
}
