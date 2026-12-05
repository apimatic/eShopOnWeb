using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Maxio settings, bound from the "Maxio:" configuration section.</summary>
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
    /// Registers the Maxio client and the billing service. Throws at startup when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings
        {
            ApiKey = configuration["Maxio:ApiKey"],
            Subdomain = configuration["Maxio:Subdomain"],
            Environment = configuration["Maxio:Environment"],
            BaseUrl = configuration["Maxio:BaseUrl"],
        };

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is required.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' is required.");

        var useEu = string.Equals(settings.Environment.Trim(), "Eu", StringComparison.OrdinalIgnoreCase);
        if (!useEu && !string.Equals(settings.Environment.Trim(), "Us", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(settings.BaseUrl))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'Us' or 'Eu'.");

        var baseUrl = settings.BaseUrl?.Trim();
        if (!string.IsNullOrEmpty(baseUrl) &&
            !(Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")))
            throw new InvalidOperationException("Configuration value 'Maxio:BaseUrl' must be an absolute http(s) URL.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(20);
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrEmpty(baseUrl))
            {
                // Used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
