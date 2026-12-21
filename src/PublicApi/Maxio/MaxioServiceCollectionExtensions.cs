using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required key is missing/blank (message names keys, never values).
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(MaxioSettings.IsValid, "Maxio configuration is missing or invalid (see Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, Maxio:BaseUrl).")
            .ValidateOnStart();

        // The client is a singleton: options are built once on first resolution, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = new MaxioSettings();
                configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
                var problem = MaxioSettings.Validate(settings);
                if (problem is not null) throw new InvalidOperationException(problem);

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Verbatim override, whichever environment template would have been selected.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }

                // Per-attempt timeout; whole-call budget is enforced by MaxioSubscriptionService.
                options.Timeout = TimeSpan.FromSeconds(20);
                // Writes are POSTs and are not resent by the SDK (default). Reads may be retried a little.
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Customer name/email travel in request bodies: never log bodies.
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
