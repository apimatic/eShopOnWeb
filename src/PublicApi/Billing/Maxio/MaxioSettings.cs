using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is ever hard-coded: in Development
/// they come from user-secrets, elsewhere from environment variables (<c>Maxio__ApiKey</c>, …) or a secret store.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (HTTP Basic username; the password is the literal "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the API host is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose plans this shop offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — per-attempt timeout for one HTTP attempt to Maxio.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary><c>Maxio:RequestBudgetSeconds</c> — the total time one shopper request may spend calling Maxio.</summary>
    public int RequestBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:MaxPlanPages</c> — page cap (200 plans per page) when reading the plan catalog.</summary>
    public int MaxPlanPages { get; set; } = 10;

    public bool IsEuRegion => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Refuses to start the host on missing or malformed Maxio settings (wired with <c>ValidateOnStart</c>).
/// Messages name the configuration key, never a value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the Maxio__ApiKey environment variable or your secret store.");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (hasBaseUrl)
        {
            if (!Uri.TryCreate(settings.BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
        }
        else if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }

        if (!string.IsNullOrWhiteSpace(settings.Environment)
            && !string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be 'US' or 'EU' when it is set.");

        if (settings.AttemptTimeoutSeconds is < 1 or > 120)
            failures.Add("Maxio:AttemptTimeoutSeconds must be between 1 and 120.");
        if (settings.RequestBudgetSeconds < settings.AttemptTimeoutSeconds)
            failures.Add("Maxio:RequestBudgetSeconds must be at least Maxio:AttemptTimeoutSeconds.");
        if (settings.MaxPlanPages is < 1 or > 100)
            failures.Add("Maxio:MaxPlanPages must be between 1 and 100.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
