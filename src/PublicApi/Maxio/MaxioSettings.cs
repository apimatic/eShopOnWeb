using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client and the billing service. Throws at startup (host refuses to boot)
    /// when the settings are unusable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it in user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");

        var useEu = false;
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            if (settings.Environment.Equals("EU", StringComparison.OrdinalIgnoreCase)) useEu = true;
            else if (!settings.Environment.Equals("US", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(15);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions
            {
                // explicit factory: stops MAXIO_ADVANCED_BILLING_LOG=trace from enabling body logging
                LoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                LogRequestBody = false,
            };

            if (useEu)
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }
        });
        services.AddSingleton<WriteClaims>();
        services.AddSingleton<MaxioBilling>();
        return services;
    }
}
