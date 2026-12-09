using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Registers the Maxio client from the "Maxio:" configuration section (ApiKey, Subdomain, Environment, BaseUrl).
    /// Refuses to start when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var apiKey = configuration[$"{SectionName}:ApiKey"];
        var subdomain = configuration[$"{SectionName}:Subdomain"];
        var environment = configuration[$"{SectionName}:Environment"];
        var baseUrl = configuration[$"{SectionName}:BaseUrl"];

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or configuration before starting the app.");
        }
        var baseUrlSet = !string.IsNullOrWhiteSpace(baseUrl);
        if (string.IsNullOrWhiteSpace(subdomain) && (!baseUrlSet || baseUrl!.Contains("{site}", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or configuration before starting the app.");
        }

        var useEu = string.Equals(environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole request is bounded in BillingService
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

            if (!string.IsNullOrWhiteSpace(subdomain))
            {
                options.Server.Production.Us.Site = subdomain;
                options.Server.Production.Eu.Site = subdomain;
            }
            if (baseUrlSet)
            {
                if (useEu) options.Server.Production.Eu.BaseUrl = baseUrl!;
                else options.Server.Production.Us.BaseUrl = baseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
