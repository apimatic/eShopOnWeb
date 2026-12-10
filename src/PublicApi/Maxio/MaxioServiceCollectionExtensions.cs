using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (a singleton: the options are built once, when it is first resolved,
    /// so a rotated API key takes effect only after a restart) and the billing service.
    /// Throws at startup when the <c>Maxio:</c> settings are unusable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in MaxioBillingService
                // The customer's name/email travel in subscribe bodies: never log request bodies.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

                var site = settings.Subdomain?.Trim();
                var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
                if (settings.IsEu)
                {
                    if (!string.IsNullOrEmpty(site)) options.Server.Production.Eu.Site = site;
                    if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    if (!string.IsNullOrEmpty(site)) options.Server.Production.Us.Site = site;
                    if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioWriteClaims>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
