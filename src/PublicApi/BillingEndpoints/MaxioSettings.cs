using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Maxio settings, bound from the "Maxio" configuration section.</summary>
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
    /// <summary>Registers the Maxio client (built once) and the billing service. Throws at startup on bad settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with dotnet user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");

        var env = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            env = settings.Environment.Trim().ToUpperInvariant() switch
            {
                "US" => ServerEnvironment.Us,
                "EU" => ServerEnvironment.Eu,
                _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
            };
        }

        string? baseUrl = null;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL.");
            baseUrl = settings.BaseUrl.Trim();
        }

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15);
            // The app owns write recovery; the SDK may only resend reads.
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                IdempotentMethods = new[] { System.Net.Http.HttpMethod.Get, System.Net.Http.HttpMethod.Head }
            };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (baseUrl != null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            options.Logging = new LoggingOptions { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
