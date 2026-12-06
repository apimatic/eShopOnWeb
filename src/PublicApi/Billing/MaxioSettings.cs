using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when a required key is missing or blank. Never echoes values.</summary>
    public void Validate()
    {
        static void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException(
                    $"{SECTION}:{key} is not configured. Set it through user-secrets or the environment before starting the app.");
            }
        }

        Require(ApiKey, nameof(ApiKey));
        Require(Subdomain, nameof(Subdomain));
        Require(Environment, nameof(Environment));

        if (!string.Equals(Environment!.Trim(), "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{SECTION}:{nameof(Environment)} must be 'us' or 'eu'.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SECTION}:{nameof(BaseUrl)} must be an absolute URL when set.");
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, fails fast when it is incomplete, and registers the SDK client
    /// and the billing service. The options are built once when the singleton client is first resolved,
    /// so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in BillingService
            options.Retry = new RetryOptions { MaxRetries = 2 };

            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
            if (string.Equals(settings.Environment!.Trim(), "eu", StringComparison.OrdinalIgnoreCase))
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            // request bodies carry customer names/emails: keep body logging off
            // (the DI extension fills LoggerFactory from the host, which also disarms MAXIO_ADVANCED_BILLING_LOG)
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
