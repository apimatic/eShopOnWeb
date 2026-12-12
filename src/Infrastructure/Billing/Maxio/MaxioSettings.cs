using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value has a built-in default that
/// points at a real site or catalog: the same build runs against any Maxio site.
/// Secrets (the API key) come from user-secrets in Development and from the environment / a secret store elsewhere.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (sent as the Basic-auth user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the handle of the product family whose products are the offered plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/> (e.g. a proxy or a mock server).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — per-attempt HTTP timeout. Default 15.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary><c>Maxio:ReadBudgetSeconds</c> — total budget of one read call, retries included. Default 20.</summary>
    public int ReadBudgetSeconds { get; set; } = 20;

    /// <summary><c>Maxio:WriteBudgetSeconds</c> — total budget of one write call. Default 30.</summary>
    public int WriteBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:PlanCatalogMaxPages</c> — page cap (200 products per page) when reading the plan catalog. Default 5.</summary>
    public int PlanCatalogMaxPages { get; set; } = 5;

    internal bool IsEuEnvironment => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    internal bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/> (registered with <c>ValidateOnStart</c>), so a missing
/// credential stops the host from booting instead of failing the first shopper's request.
/// Messages name the configuration key, never its value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add("Maxio:ApiKey is not configured. Set it via user-secrets, the MAXIO_API_KEY environment variable or your secret store.");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured (MAXIO_DEFAULT_PRODUCT_FAMILY).");

        if (settings.HasBaseUrl)
        {
            if (!Uri.TryCreate(settings.BaseUrl!.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        }
        else if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured (MAXIO_SITE_SUBDOMAIN), and no Maxio:BaseUrl override is set.");
        }

        if (!string.IsNullOrWhiteSpace(settings.Environment) && !settings.IsEuEnvironment &&
            !string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be 'US' or 'EU' when set.");

        if (settings.AttemptTimeoutSeconds <= 0 || settings.ReadBudgetSeconds <= 0 || settings.WriteBudgetSeconds <= 0)
            failures.Add("Maxio:AttemptTimeoutSeconds, Maxio:ReadBudgetSeconds and Maxio:WriteBudgetSeconds must be positive.");

        if (settings.PlanCatalogMaxPages <= 0)
            failures.Add("Maxio:PlanCatalogMaxPages must be positive.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
