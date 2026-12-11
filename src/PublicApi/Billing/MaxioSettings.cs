using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (singleton) and the billing service. Throws at startup,
    /// naming the missing key, when a setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required when Maxio:BaseUrl is not set).");

        ServerEnvironment environment;
        if (string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Us;
        else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Eu;
        else
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        var isUs = environment == ServerEnvironment.Us;
        var apiKey = settings.ApiKey;
        var subdomain = settings.Subdomain?.Trim();
        var baseUrl = settings.BaseUrl;

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Environment = environment;
            if (isUs)
            {
                if (!string.IsNullOrWhiteSpace(subdomain)) options.Server.Production.Us.Site = subdomain;
                if (hasBaseUrl) options.Server.Production.Us.BaseUrl = baseUrl!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(subdomain)) options.Server.Production.Eu.Site = subdomain;
                if (hasBaseUrl) options.Server.Production.Eu.BaseUrl = baseUrl!;
            }

            // Timeout is per attempt; the whole-request ceiling is enforced in BillingService.
            options.Timeout = TimeSpan.FromSeconds(15);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // Never log request bodies (customer e-mail).
            options.Logging = options.Logging with { LogRequestBody = false };
        });

        services.AddHttpContextAccessor();
        services.AddScoped<BillingService>();
        return services;
    }
}
