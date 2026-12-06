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
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Refuses to start the host when a setting is missing or malformed. Messages name the key, never its value.
    /// </summary>
    public ServerEnvironment ResolveEnvironment()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute http(s) URL.");

        if (string.IsNullOrWhiteSpace(Environment) || Environment.Trim().Equals("us", StringComparison.OrdinalIgnoreCase))
            return ServerEnvironment.Us;
        if (Environment.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase))
            return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (a singleton: options are captured once, so a rotated key needs a restart).
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = settings.ResolveEnvironment(); // fail fast at startup

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = environment;
            if (environment == ServerEnvironment.Eu)
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            else
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // an explicit override is used verbatim as the API base address
                if (environment == ServerEnvironment.Eu)
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                else
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
            }

            options.Timeout = TimeSpan.FromSeconds(5); // per attempt; the whole call is bounded by MaxioBillingService
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromSeconds(1) };
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
