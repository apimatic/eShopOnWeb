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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public static class SubscriptionBillingServiceCollectionExtensions
{
    /// <summary>Bounds one attempt; <see cref="SubscriptionBillingService.CallBudget"/> bounds a whole request.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        // Fail at startup, naming the missing key, rather than on the first shopper's request.
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey),
                "Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain) || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "Set Maxio:Subdomain, or Maxio:BaseUrl to override the API address.")
            .Validate(o => o.HasValidBaseUrl(), "Maxio:BaseUrl must be an absolute http or https URL.")
            .Validate(o => o.HasValidEnvironment(), "Maxio:Environment must be US or EU.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(client => Configure(client, section.Get<MaxioOptions>() ?? new MaxioOptions()))
            // The client is a singleton, so recycle pooled connections to keep picking up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The default HttpClient loggers print the full query string, which carries the customer
            // reference. The SDK's own logger masks it.
            .RemoveAllLoggers();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }

    internal static void Configure(MaxioAdvancedBillingClientOptions client, MaxioOptions maxio)
    {
        // Maxio takes the API key as the Basic user name, with the literal password "x".
        client.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
        client.Timeout = AttemptTimeout;
        client.Retry = new RetryOptions { MaxRetries = 2 };

        var europe = string.Equals(maxio.Environment, "EU", StringComparison.OrdinalIgnoreCase);
        client.Environment = europe ? ServerEnvironment.Eu : ServerEnvironment.Us;

        if (!string.IsNullOrWhiteSpace(maxio.Subdomain))
        {
            client.Server.Production.Us.Site = maxio.Subdomain;
            client.Server.Production.Eu.Site = maxio.Subdomain;
        }

        if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
        {
            client.Server.Production.Us.BaseUrl = maxio.BaseUrl;
            client.Server.Production.Eu.BaseUrl = maxio.BaseUrl;
        }
    }
}
