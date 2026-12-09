using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioRegistration
{
    /// <summary>Registers the Maxio client from the "Maxio:" configuration section. Throws at startup when it is incomplete.</summary>
    public static IServiceCollection AddMaxio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var us = string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase);
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API's base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }

            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in MaxioService
            // Only reads are resent by the SDK; every write is owned by the claim / settle paths.
            options.Retry = new RetryOptions
            {
                IdempotentMethods = new[] { HttpMethod.Get, HttpMethod.Head },
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<ClaimStore>();
        services.AddScoped<MaxioService>();
        return services;
    }
}
