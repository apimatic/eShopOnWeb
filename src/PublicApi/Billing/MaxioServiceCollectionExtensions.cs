using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => MaxioSettings.Validate(s) == null, "Maxio settings are missing or invalid (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, optional Maxio:BaseUrl).")
            .ValidateOnStart();

        // The options object is built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            // The callback runs when the singleton is first resolved; the settings were validated at startup.
            var settings = new MaxioSettings();
            configuration.GetSection(MaxioSettings.CONFIG_NAME).Bind(settings);
            var problem = MaxioSettings.Validate(settings);
            if (problem != null) throw new InvalidOperationException(problem);

            var eu = string.Equals(settings.Environment!.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            if (eu) options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            else options.Server.Production.Us.Site = settings.Subdomain!.Trim();

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                if (eu) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(20);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // No request-body logging: payloads carry customer PII. Assigned explicitly so MAXIO_ADVANCED_BILLING_LOG cannot force it.
            options.Logging = new LoggingOptions { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
