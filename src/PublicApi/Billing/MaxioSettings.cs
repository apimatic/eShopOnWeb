using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// Values are never stored in the repository: in development they come from .NET user-secrets,
/// elsewhere from the environment (<c>Maxio__ApiKey</c>-style variables, or the MAXIO_* variables
/// mapped by <see cref="MaxioConfigurationExtensions.AddMaxioEnvironmentVariables"/>) or a secret store.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set, used verbatim as the API base address
    /// instead of the one derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — optional per-attempt timeout for one HTTP attempt (default 10).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary><c>Maxio:RequestBudgetSeconds</c> — optional total budget for all Maxio calls one API request makes (default 30).</summary>
    public int RequestBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:PlanCacheSeconds</c> — optional; how long a complete plan list is reused (default 60, 0 disables).</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Startup validation: the host refuses to start when a required Maxio setting is missing or blank,
/// instead of failing on the first request. Messages name the key, never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the environment (MAXIO_API_KEY or Maxio__ApiKey) or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            failures.Add("Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set). Set it via user-secrets or the environment (MAXIO_SITE_SUBDOMAIN or Maxio__Subdomain).");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured. Set it via user-secrets or the environment (MAXIO_DEFAULT_PRODUCT_FAMILY or Maxio__ProductFamilyHandle).");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
            && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            failures.Add("Maxio:BaseUrl is set but is not an absolute http(s) URL.");
        if (!string.IsNullOrWhiteSpace(settings.Environment)
            && !string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be 'US' or 'EU'.");
        if (settings.AttemptTimeoutSeconds <= 0)
            failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (settings.RequestBudgetSeconds <= 0)
            failures.Add("Maxio:RequestBudgetSeconds must be positive.");
        if (settings.PlanCacheSeconds < 0)
            failures.Add("Maxio:PlanCacheSeconds must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
