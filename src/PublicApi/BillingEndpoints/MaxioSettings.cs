using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Settings read from the "Maxio:" configuration section (user-secrets, environment, ...).
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Validates the Maxio settings (the host refuses to start when one is missing) and registers the SDK client.
    /// The options are built once, when the client is first resolved; a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank.");

        ServerEnvironment environment;
        switch (settings.Environment?.Trim().ToUpperInvariant())
        {
            case "US": environment = ServerEnvironment.Us; break;
            case "EU": environment = ServerEnvironment.Eu; break;
            default:
                throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'US' or 'EU'.");
        }

        string? baseUrl = null;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            baseUrl = settings.BaseUrl.Trim();
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
                throw new InvalidOperationException("Configuration value 'Maxio:BaseUrl' must be an absolute URL.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (baseUrl != null)
            {
                // used verbatim as the API base address
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in BillingService
            // never log request bodies (customer personal data); explicit factory so MAXIO_ADVANCED_BILLING_LOG cannot arm it
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
