using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (a singleton: the options are built once, so a rotated secret
    /// needs a restart) and the billing service. Throws at startup when the <c>Maxio:</c> settings are missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Maxio's HTTP Basic scheme: the API key is the user name, the password is the fixed literal "x".
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = MaxioBillingService.AttemptTimeout; // per attempt; the whole request is bounded in the service

            if (settings.Environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (settings.BaseUrl is not null) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain;
                if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
