using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured.")]
    public string? ApiKey { get; set; }

    /// <summary>Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured.")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional. Payment collection method sent when subscribing (automatic, remittance, prepaid or invoice,
    /// as valid for the site). Leave unset to use the site default. Use remittance/invoice for plans that
    /// must be subscribable without card capture.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Whole-call budget for one Maxio operation (seconds).</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary>Per-attempt HTTP timeout (seconds).</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;
}
