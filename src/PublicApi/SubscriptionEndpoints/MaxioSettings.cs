using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio" configuration section. Secrets (ApiKey) come from user-secrets / environment, never from a repo file.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: "Us" (default) or "Eu" - which Maxio hosting region the site lives in.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional: how new subscriptions are collected - "automatic", "remittance", "invoice" or "prepaid" (which are valid depends on the
    /// site's billing architecture). When unset Maxio applies its own default (automatic, which needs a payment method for paid plans).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Per-attempt timeout of one Maxio call (seconds).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget of one endpoint call incl. all Maxio calls (seconds).</summary>
    public int TotalTimeoutSeconds { get; set; } = 30;

    public bool IsEu => string.Equals(Environment, "Eu", StringComparison.OrdinalIgnoreCase);

    public MaxioAdvancedBilling.Models.Enums.CollectionMethod? CollectionMethodOrNull() => PaymentCollectionMethod?.Trim().ToLowerInvariant() switch
    {
        "automatic" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Automatic,
        "remittance" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance,
        "invoice" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice,
        "prepaid" => MaxioAdvancedBilling.Models.Enums.CollectionMethod.Prepaid,
        _ => null
    };

    /// <summary>Throws (names the missing key, never echoes a value) when the settings are unusable.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            missing.Add($"{SectionName}:{nameof(Subdomain)} (or {SectionName}:{nameof(BaseUrl)})");
        if (missing.Count > 0)
            throw new InvalidOperationException("Maxio is not configured. Missing: " + string.Join(", ", missing) +
                ". Set them via user-secrets or environment variables (e.g. Maxio__ApiKey).");
        if (!string.IsNullOrWhiteSpace(PaymentCollectionMethod) && CollectionMethodOrNull() is null)
            throw new InvalidOperationException($"{SectionName}:{nameof(PaymentCollectionMethod)} must be automatic, remittance, invoice or prepaid.");
        if (AttemptTimeoutSeconds <= 0 || TotalTimeoutSeconds <= 0)
            throw new InvalidOperationException("Maxio timeouts must be positive.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds + validates settings at startup (host refuses to start when broken) and registers the singleton SDK client.</summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        // The options are built once when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            if (settings.IsEu)
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            // Request bodies carry customer PII: LogRequestBody stays off (default); the DI extension assigns the host's LoggerFactory.
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioSubscriptionService>();
        return services;
    }
}
