using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is hard-coded: the
/// credentials and site come from user-secrets (development) or the host's configuration
/// provider / environment (deployment), so the same build runs against any Maxio site and catalog.
/// </summary>
public sealed class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — Maxio API key (sent as the HTTP Basic username).</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain the base URL is derived from.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as plans.</summary>
    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address
    /// instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional Maxio region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>Per-attempt timeout for a single HTTP attempt to Maxio.</summary>
    [Range(1, 120)]
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for all Maxio calls made while serving one API request.</summary>
    [Range(1, 300)]
    public int RequestBudgetSeconds { get; set; } = 30;

    /// <summary>Budget for re-reading Maxio to settle a write whose outcome is unknown.</summary>
    [Range(1, 120)]
    public int ReconcileBudgetSeconds { get; set; } = 15;

    /// <summary>How long the plan list read from Maxio is cached in memory.</summary>
    [Range(0, 3600)]
    public int PlanCacheSeconds { get; set; } = 60;

    /// <summary>Page cap when walking the product family's products (200 products per page).</summary>
    [Range(1, 100)]
    public int MaxPlanPages { get; set; } = 10;

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Messages name the configuration key, never a value.
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
        {
            yield return new ValidationResult(
                "Maxio:Subdomain is not configured (and no Maxio:BaseUrl override is set).",
                new[] { nameof(Subdomain), nameof(BaseUrl) });
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
        {
            yield return new ValidationResult("Maxio:BaseUrl must be an absolute http(s) URL.", new[] { nameof(BaseUrl) });
        }

        if (!string.IsNullOrWhiteSpace(Environment)
            && !string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !IsEu)
        {
            yield return new ValidationResult("Maxio:Environment must be 'US' or 'EU' when set.", new[] { nameof(Environment) });
        }
    }
}
