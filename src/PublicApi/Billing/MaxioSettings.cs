using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioRegistration
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when one is missing),
    /// then registers the SDK client as a singleton. The options are built once, when the client is first resolved.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        Validate(settings);
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var environment = ParseEnvironment(settings.Environment!);
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the total is bounded in MaxioGateway
            options.Logging = options.Logging with { LogRequestBody = false };

            var baseUrl = settings.BaseUrl;
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(baseUrl)) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(baseUrl)) options.Server.Production.Us.BaseUrl = baseUrl;
            }
        });
        return services;
    }

    private static ServerEnvironment ParseEnvironment(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU."),
        };

    private static void Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment (Maxio__ApiKey).");
        if (string.IsNullOrWhiteSpace(s.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        ParseEnvironment(s.Environment);
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL.");
        }
    }
}
