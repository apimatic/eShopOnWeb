using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // Refuse to start rather than fail on the first shopper's request. Messages name keys, never values.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Set Maxio:Subdomain (or Maxio:BaseUrl).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            // The client is a singleton, so recycle connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new SubscriptionBillingTimings());
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
        options.Environment = ServerEnvironment.Us;

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }

        // Per attempt; the whole-request ceiling is SubscriptionBillingTimings.RequestBudget.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2 };
    }
}
