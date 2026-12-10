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
    /// <summary>
    /// Registers the Maxio SDK client (singleton, built once on first use) and the billing service.
    /// Fails at startup when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x" // Maxio protocol constant: the API key is the user name, the password is "x"
                };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };

                var production = options.Server.Production;
                switch (settings.ParsedEnvironment)
                {
                    case MaxioEnvironment.Eu:
                        options.Environment = ServerEnvironment.Eu;
                        production.Eu.Site = settings.Subdomain!;
                        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Eu.BaseUrl = settings.BaseUrl!;
                        break;
                    default:
                        options.Environment = ServerEnvironment.Us;
                        production.Us.Site = settings.Subdomain!;
                        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Us.BaseUrl = settings.BaseUrl!;
                        break;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
