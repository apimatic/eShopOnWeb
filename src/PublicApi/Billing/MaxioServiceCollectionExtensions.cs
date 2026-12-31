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

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        // Refuse to start on a missing setting rather than failing on a shopper's first request.
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey),
                "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain) || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).")
            .Validate(o => o.HasValidBaseUrl(),
                "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        // The callback runs when the client is first resolved, so late configuration sources are honoured.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioOptions>()!))
            // The client is a singleton, so recycle connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    public static void Configure(MaxioAdvancedBillingClientOptions options, MaxioOptions settings)
    {
        // Maxio takes the API key as the user name; the password is the fixed value "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain;
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
    }
}
