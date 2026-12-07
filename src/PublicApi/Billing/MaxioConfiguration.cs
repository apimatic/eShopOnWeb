using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioConfiguration
{
    /// <summary>
    /// Reads <c>Maxio:ApiKey</c>, <c>Maxio:Subdomain</c>, <c>Maxio:Environment</c> and the optional
    /// <c>Maxio:BaseUrl</c>; throws at startup when one is missing or invalid (no first-call surprise).
    /// The options are built once, when the client is first resolved, so a rotated secret needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the deployment configuration.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the deployment configuration.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");

        var environment = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
        };

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        if (baseUrl != null && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");

        var apiKey = settings.ApiKey.Trim();
        var subdomain = settings.Subdomain.Trim();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20);      // per attempt
            options.Retry = RetryOptions.Disabled();         // the application owns write recovery
            options.Server.Production.Us.Site = subdomain;
            options.Server.Production.Eu.Site = subdomain;
            if (baseUrl != null)
            {
                // used verbatim as the API base address
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
