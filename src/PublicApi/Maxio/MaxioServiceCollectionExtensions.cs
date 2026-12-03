using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and billing service. Throws at startup when a credential is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the Maxio__ApiKey environment variable.");
        }
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var eu = string.Equals(settings.Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole call is bounded in MaxioBilling.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                var url = settings.BaseUrl!.Trim();
                options.Server.Production.Us.BaseUrl = url;
                options.Server.Production.Eu.BaseUrl = url;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBilling>();
        return services;
    }
}
