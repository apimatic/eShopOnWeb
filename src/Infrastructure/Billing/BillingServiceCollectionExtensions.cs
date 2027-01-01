using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio subscription billing. Throws at startup when a required "Maxio:" setting is missing,
    /// rather than failing on the first request. A rotated API key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
        settings.Validate();
        services.AddSingleton(Options.Create(settings));

        services.AddMaxioAdvancedBillingClient(o =>
        {
            o.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            o.Server.Production.Us.Site = settings.Subdomain ?? "";
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                o.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();   // verbatim override
            o.Timeout = TimeSpan.FromSeconds(20);          // per attempt; the whole call is bounded by the service
            o.Retry = new RetryOptions { MaxRetries = 2 };  // SDK only resends reads/DELETE (and 408/425/429/503)
            o.Logging = new LoggingOptions { LogRequestBody = false };   // request bodies carry customer PII
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
