using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Fails fast at startup when a setting is missing or blank.
        var settings = MaxioSettings.Load(configuration);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            bool eu = settings.Environment!.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase);
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Optional override: used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            // Bound the total time a request can spend: per-attempt 20 s, at most 2 retries (GET/PUT/DELETE only).
            options.Timeout = TimeSpan.FromSeconds(20);
            options.Retry = options.Retry with { MaxRetries = 2 };
            // Customer names/emails travel in request bodies: never log them.
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
