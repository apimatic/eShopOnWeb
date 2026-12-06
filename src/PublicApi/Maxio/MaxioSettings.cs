using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds <c>Maxio:*</c>, refuses to start when a required value is missing, and registers one long-lived SDK client
    /// plus the billing service. The options are captured once, when the client is first resolved.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = ParseEnvironment(settings.Environment);

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; the whole call is bounded in MaxioBillingService
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };

            if (environment == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ServerEnvironment.Us;
        if (string.Equals(value.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(value.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
