using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section. Values come from configuration (user-secrets / environment), never from code.</summary>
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
    /// Registers the Maxio SDK client (singleton, built once at first resolve) and the billing service.
    /// Fails startup when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration key 'Maxio:ApiKey' is required.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration key 'Maxio:Subdomain' is required unless 'Maxio:BaseUrl' is set.");
        var useEu = settings.Environment?.Trim().ToLowerInvariant() switch
        {
            "us" => false,
            "eu" => true,
            _ => throw new InvalidOperationException("Configuration key 'Maxio:Environment' is required and must be 'US' or 'EU'.")
        };

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10);
                options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                if (useEu)
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain!;
                    if (hasBaseUrl) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain!;
                    if (hasBaseUrl) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<IMaxioBilling, MaxioBilling>();
        return services;
    }
}
