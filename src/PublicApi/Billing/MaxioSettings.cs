using System;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override: used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment()
    {
        return Environment!.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException($"Maxio:Environment must be 'US' or 'EU'.")
        };
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration(MaxioSettings.CONFIG_NAME)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is missing or blank.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is missing or blank.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Environment), "Maxio:Environment is missing or blank.")
            .Validate(s => string.IsNullOrWhiteSpace(s.Environment)
                || new[] { "US", "EU" }.Contains(s.Environment.Trim(), StringComparer.OrdinalIgnoreCase),
                "Maxio:Environment must be 'US' or 'EU'.")
            .ValidateOnStart();

        // The SDK's own registration is built from a callback without access to the container, so the
        // client is registered here, from the validated settings. Options are captured once, when the
        // client is first resolved: a rotated key takes effect on restart.
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(static c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Environment = settings.ResolveEnvironment(),
                // Bounds a whole call, including SDK retries.
                Timeout = TimeSpan.FromSeconds(30),
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            options.Logging = options.Logging with
            {
                LoggerFactory = sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()
            };
            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
        return services;
    }
}
