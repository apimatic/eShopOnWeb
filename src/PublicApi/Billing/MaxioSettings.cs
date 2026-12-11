using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section. No values are defaulted for secrets or site identity.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured. Set it via user-secrets, environment (Maxio__ApiKey) or a secret store.")]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:Subdomain is not configured.")]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured.")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of the subdomain-derived one.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt HTTP timeout.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 8;

    /// <summary>Total budget for all Maxio calls made on behalf of one inbound request.</summary>
    public int CallBudgetSeconds { get; set; } = 35;

    /// <summary>Upper bound on catalog pages walked (200 plans per page).</summary>
    public int MaxCatalogPages { get; set; } = 5;

    /// <summary>A claim still unsettled after this long is considered abandoned and is reconciled.</summary>
    public int StaleClaimSeconds { get; set; } = 120;
}
