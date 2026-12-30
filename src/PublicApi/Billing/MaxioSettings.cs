using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values are supplied by user-secrets (development),
/// environment variables or a secret store — never by a file in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — the hosting region of the site: <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — bound on a single HTTP attempt (default 15 s).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary><c>Maxio:CallBudgetSeconds</c> — bound on one Maxio call including SDK retries (default 30 s).</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:PlanCacheSeconds</c> — how long the plan catalog is cached (default 60 s, 0 disables).</summary>
    public int PlanCacheSeconds { get; set; } = 60;

    public bool IsEuRegion => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Fails host start-up when a required Maxio setting is missing. Messages name the configuration key only —
/// never the value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured (set it via user-secrets, the MAXIO_API_KEY environment variable or your secret store).");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured (or MAXIO_DEFAULT_PRODUCT_FAMILY).");

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
                failures.Add("Maxio:Subdomain is not configured (or MAXIO_SITE_SUBDOMAIN); it is required unless Maxio:BaseUrl is set.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl.Trim(), UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when it is set.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Environment)
            && !string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be US or EU when it is set.");

        if (settings.AttemptTimeoutSeconds <= 0)
            failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (settings.CallBudgetSeconds <= 0)
            failures.Add("Maxio:CallBudgetSeconds must be positive.");
        if (settings.PlanCacheSeconds < 0)
            failures.Add("Maxio:PlanCacheSeconds must not be negative.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
