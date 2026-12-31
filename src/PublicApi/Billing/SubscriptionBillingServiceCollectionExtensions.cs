using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class SubscriptionBillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        // The host refuses to start when billing is misconfigured. Messages name keys, never values.
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain) || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).")
            .Validate(o => o.HasUsableBaseUrl, "Maxio:BaseUrl must be an absolute http or https address.")
            .Validate(o => o.HasKnownEnvironment, "Maxio:Environment must be US or EU when set.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
                Configure(options, section.Get<MaxioOptions>() ?? new MaxioOptions()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton, so connections must be recycled to pick up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The default HttpClient loggers print full URLs, which carry the customer reference.
            // The SDK's own request log masks query values.
            .RemoveAllLoggers();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new SubscriptionTimings());
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<IShopperDirectory, ShopperDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioOptions settings)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
        options.Timeout = TimeSpan.FromSeconds(10);              // per attempt
        options.Retry = new RetryOptions { MaxRetries = 2 };     // writes turn retries off per call

        if (settings.UsesEuropeanEnvironment)
        {
            options.Environment = ServerEnvironment.Eu;
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                options.Server.Production.Eu.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
    }
}
