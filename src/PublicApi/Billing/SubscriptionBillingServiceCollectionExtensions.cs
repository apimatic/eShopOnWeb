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
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class SubscriptionBillingServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // A missing setting stops the host here instead of failing on the first shopper's request.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => s.HasSiteAddress,
                "Configure Maxio:Subdomain or Maxio:BaseUrl.")
            .Validate(s => s.HasValidBaseUrl,
                "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        // The callback runs when the client is first resolved, so it sees every configuration source.
        services.AddMaxioAdvancedBillingClient(options =>
                Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton; recycle connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddScoped<CurrentSubscriber>();
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the basic-auth user name; the password is always "x".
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

        // Per attempt. The subscription service bounds each operation as a whole.
        options.Timeout = TimeSpan.FromSeconds(10);
        // Reads only: writes turn retries off per call.
        options.Retry = new RetryOptions { MaxRetries = 2 };
    }
}
