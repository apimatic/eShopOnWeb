using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public static class MaxioSetup
{
    public const string SECTION = "Maxio";

    /// <summary>
    /// Registers the Maxio SDK client from the "Maxio:" configuration section. Fails fast at start-up
    /// when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SECTION);
        var apiKey = section["ApiKey"];
        var subdomain = section["Subdomain"];
        var environment = section["Environment"];
        var baseUrl = section["BaseUrl"];

        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing.");
        if (string.IsNullOrWhiteSpace(subdomain)) throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing.");
        if (string.IsNullOrWhiteSpace(environment)) throw new InvalidOperationException("Configuration value 'Maxio:Environment' is missing.");

        var serverEnvironment = environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be US or EU.")
        };

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Environment = serverEnvironment;
            options.Timeout = TimeSpan.FromSeconds(15);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Server.Production.Us.Site = subdomain;
            options.Server.Production.Eu.Site = subdomain;
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        });
        services.AddScoped<MaxioService>();
        return services;
    }
}
