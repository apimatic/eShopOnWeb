using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section.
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
    /// <summary>
    /// Binds Maxio settings, refuses to start when one is missing, and registers the SDK client.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SECTION).Bind(settings);

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank (required unless 'Maxio:BaseUrl' is set).");
        if (!TryParseEnvironment(settings.Environment, out var environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'US' or 'EU'.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt

            if (environment == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }

    private static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Eu;
            return true;
        }
        return false;
    }
}
