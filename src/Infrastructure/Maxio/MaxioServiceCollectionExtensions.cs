using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and <see cref="ISubscriptionBillingService"/>. Settings come from the
    /// <c>Maxio</c> section (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl); the host refuses to start
    /// when a required one is blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Configure(o =>
            {
                var r = Resolve(configuration);
                o.ApiKey = r.ApiKey;
                o.Subdomain = r.Subdomain;
                o.ProductFamilyHandle = r.ProductFamilyHandle;
                o.BaseUrl = r.BaseUrl;
                o.PaymentCollectionMethod = r.PaymentCollectionMethod;
            })
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured (set it via user-secrets or the environment).")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => CollectionMethod.TryGetKnownValue(o.PaymentCollectionMethod, out _), "Maxio:PaymentCollectionMethod is not a known collection method.")
            .ValidateOnStart();

        // The SDK options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(sdk => Apply(sdk, Resolve(configuration)))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    private static MaxioOptions Resolve(IConfiguration configuration)
    {
        var o = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
        // Fall back to the deployment's well-known variables when the section leaves a key blank.
        o.ApiKey = FirstNonBlank(o.ApiKey, configuration["MAXIO_API_KEY"]);
        o.Subdomain = FirstNonBlank(o.Subdomain, configuration["MAXIO_SITE_SUBDOMAIN"]);
        o.ProductFamilyHandle = FirstNonBlank(o.ProductFamilyHandle, configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"]);
        return o;
    }

    private static string? FirstNonBlank(string? a, string? b) => string.IsNullOrWhiteSpace(a) ? b : a;

    private static void Apply(MaxioAdvancedBillingClientOptions sdk, MaxioOptions maxio)
    {
        sdk.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
        sdk.Timeout = TimeSpan.FromSeconds(15); // per attempt; the service bounds the whole call at 45 s
        sdk.Retry = new RetryOptions { MaxRetries = 2 };
        sdk.Server.Production.Us.Site = maxio.Subdomain!;
        if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            sdk.Server.Production.Us.BaseUrl = maxio.BaseUrl; // verbatim override
    }
}
