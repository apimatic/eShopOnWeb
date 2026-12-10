using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or invalid.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (!TryParseEnvironment(Environment, out _))
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }

    public static bool TryParseEnvironment(string? value, out bool isEu)
    {
        isEu = false;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) { isEu = true; return true; }
        return false;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole request is bounded separately by <see cref="MaxioBilling"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: refuse to start without credentials

        MaxioSettings.TryParseEnvironment(settings.Environment, out var isEu);
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // Assign explicitly so MAXIO_ADVANCED_BILLING_LOG=trace can never force request-body logging.
            options.Logging = new LoggingOptions { LoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance };

            if (isEu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddHttpContextAccessor();
        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<MaxioBilling>();
        return services;
    }
}
