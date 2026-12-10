using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The "Maxio:" configuration section. Values come from configuration (user-secrets / environment), never from code.
/// </summary>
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
    /// <summary>Registers the Maxio client (singleton) and the billing service. Fails fast on missing settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' is missing.");

        var environment = ParseEnvironment(settings.Environment);

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
        if (baseUrl is not null && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Configuration value 'Maxio:BaseUrl' must be an absolute URI.");

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (baseUrl is not null)
            {
                // used verbatim, for whichever environment is selected
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(30); // per attempt
            // Only reads are resent by the SDK; writes are never replayed by it.
            options.Retry = new RetryOptions { IdempotentMethods = [HttpMethod.Get], MaxRetries = 2 };
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<MaxioSiteCache>();
        services.AddScoped<BillingService>();
        return services;
    }

    private static ServerEnvironment ParseEnvironment(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'US' or 'EU'.")
        };
}
