using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the subscription service. Settings come from the "Maxio" section;
    /// the host refuses to start when a required one is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured (set it via user-secrets or configuration).")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain) || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "Maxio:Subdomain is not configured.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // The client is a singleton built once on first resolution: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var maxio = new MaxioOptions();
            configuration.GetSection(MaxioOptions.SectionName).Bind(maxio);

            options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
            options.Environment = ServerEnvironment.Us;
            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = maxio.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = maxio.Subdomain!;
            }

            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole request is bounded in the service
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
