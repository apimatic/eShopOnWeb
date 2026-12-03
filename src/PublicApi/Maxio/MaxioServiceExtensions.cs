using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client and the billing service. Throws at startup when a required
    /// setting is missing or blank. The options are built once, when the client is first resolved.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (use dotnet user-secrets or an environment variable).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (use dotnet user-secrets or an environment variable).");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (use dotnet user-secrets or an environment variable).");

        var environment = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.")
        };

        string? baseUrl = null;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl.Trim(), UriKind.Absolute, out _))
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URI when set.");
            baseUrl = settings.BaseUrl.Trim();
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(30);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };

            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        });
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
