using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client from the <c>Maxio:</c> section. Throws at startup when a credential part
    /// is missing or blank, so a deployment fault is not discovered on the first call.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or another configuration source.");
        }
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or another configuration source.");
        }

        services.AddSingleton(settings);

        // The options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x" // Maxio's Basic auth: the API key is the username, the password is a constant.
            };

            var useEu = string.Equals(settings.Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API base address, instead of deriving one from the subdomain.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            // Per-attempt bound; the whole-request budget is enforced by BillingService.
            options.Timeout = TimeSpan.FromSeconds(10);
            // Reads may be resent; the SDK never resends a write (PUT/DELETE/POST are left out on purpose).
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                IdempotentMethods = new List<HttpMethod> { HttpMethod.Get, HttpMethod.Head }
            };
            // Request bodies carry customer personal data: never log them.
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
