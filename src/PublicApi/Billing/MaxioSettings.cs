using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is hard-coded: every deployment
/// supplies its own site, key and catalog (user-secrets in development, environment/secret store elsewhere).
/// </summary>
public sealed class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the plans offered. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary>Prefix of the Maxio customer <c>reference</c> that stands for an eShopOnWeb user.</summary>
    public string CustomerReferencePrefix { get; set; } = "eshop-";

    /// <summary>Per-attempt timeout of one HTTP call to Maxio.</summary>
    [Range(1, 120)]
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for all Maxio calls one inbound API request makes.</summary>
    [Range(1, 120)]
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>How long the plan catalog is cached.</summary>
    [Range(0, 3600)]
    public int PlanCatalogCacheSeconds { get; set; } = 60;

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Messages name the missing key, never the value.
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult($"{SectionName}:ApiKey is not configured.", [nameof(ApiKey)]);
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult($"{SectionName}:ProductFamilyHandle is not configured.", [nameof(ProductFamilyHandle)]);
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            yield return new ValidationResult($"{SectionName}:Subdomain (or {SectionName}:BaseUrl) is not configured.", [nameof(Subdomain)]);
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            yield return new ValidationResult($"{SectionName}:BaseUrl is not an absolute URL.", [nameof(BaseUrl)]);
        if (!string.IsNullOrWhiteSpace(Environment) && !IsEu &&
            !string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            yield return new ValidationResult($"{SectionName}:Environment must be US or EU.", [nameof(Environment)]);
    }
}
