using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class MaxioSetup
{
    public const string SECTION = "Maxio";

    /// <summary>
    /// Registers the Maxio client from the Maxio: configuration section. Fails at startup when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration config)
    {
        var apiKey = config[$"{SECTION}:ApiKey"];
        var subdomain = config[$"{SECTION}:Subdomain"];
        var environment = config[$"{SECTION}:Environment"];
        var baseUrl = config[$"{SECTION}:BaseUrl"];

        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Configuration value Maxio:ApiKey is missing.");
        if (string.IsNullOrWhiteSpace(subdomain)) throw new InvalidOperationException("Configuration value Maxio:Subdomain is missing.");
        if (string.IsNullOrWhiteSpace(environment)) throw new InvalidOperationException("Configuration value Maxio:Environment is missing.");

        var env = environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Configuration value Maxio:Environment must be US or EU.")
        };

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = env;
            options.Timeout = TimeSpan.FromSeconds(30);
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Server.Production.Us.Site = subdomain;
            options.Server.Production.Eu.Site = subdomain;
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<ClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
