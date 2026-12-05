using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioSetup
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings
        {
            ApiKey = configuration["Maxio:ApiKey"],
            Subdomain = configuration["Maxio:Subdomain"],
            Environment = configuration["Maxio:Environment"],
            BaseUrl = configuration["Maxio:BaseUrl"],
        };

        // Fail fast: refuse to start with missing/blank credentials rather than failing on the first call.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank (and 'Maxio:BaseUrl' is not set).");

        var environment = ServerEnvironment.Default();
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            if (string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
            else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
            else throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be US or EU.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            if (hasBaseUrl)
            {
                // Optional override, used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
        });
        services.AddSingleton<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
