using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required Maxio setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(MaxioSettings.IsValid,
                "Maxio configuration is incomplete: Maxio:ApiKey and Maxio:ProductFamilyHandle are required, " +
                "plus Maxio:Subdomain (or Maxio:BaseUrl).")
            .ValidateOnStart();

        // Options are built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl.Trim(); // verbatim override
                else
                    options.Server.Production.Us.Site = s.Subdomain!.Trim();
                options.Timeout = TimeSpan.FromSeconds(15);               // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };      // reads only; writes pass retries-off
                // LoggingOptions.LogRequestBody stays at its default (off): bodies carry customer PII.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
