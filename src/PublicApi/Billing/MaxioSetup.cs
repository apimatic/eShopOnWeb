using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings read from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioSetup
{
    // Per-attempt timeout; the whole request is bounded by BillingService.Budget.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Lets the sandbox credentials supplied as MAXIO_* environment variables fill any Maxio:* key that the
    /// configuration (user-secrets, appsettings, Maxio__* variables) left empty.
    /// </summary>
    public static void AddEnvironmentFallback(ConfigurationManager configuration)
    {
        var map = new (string Key, string Variable)[]
        {
            ("Maxio:ApiKey", "MAXIO_API_KEY"),
            ("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN"),
            ("Maxio:Environment", "MAXIO_ENVIRONMENT"),
        };
        var missing = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
            {
                var value = System.Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) missing[key] = value;
            }
        }
        if (missing.Count > 0) configuration.AddInMemoryCollection(missing);
    }

    public static ServerEnvironment ParseEnvironment(string value) => value.Trim().ToLowerInvariant() switch
    {
        "us" or "sandbox" or "production" => ServerEnvironment.Us,
        "eu" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException("Maxio:Environment must be one of Us, Eu, Sandbox."),
    };

    /// <summary>Validates the settings (refusing to start on a missing part) and registers the client.</summary>
    public static IServiceCollection AddMaxio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        var environment = ParseEnvironment(settings.Environment);

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions { LogRequestBody = false };
            if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        return services;
    }
}
