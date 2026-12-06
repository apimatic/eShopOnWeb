using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, refuses to start when a required value is missing, and registers
    /// the SDK client. The options are built once, when the client is first resolved, so a rotated key
    /// needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // The API key is the Basic username; Maxio's password half is the constant "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the whole-call budget is in BillingService
                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim instead of the address derived from the subdomain.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }

                // Bodies carry customer data: never log them (the SDK fills LoggerFactory from the host).
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }
}
