using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. Plan used by POST /api/subscriptions when the caller does not name one.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Optional. Maxio payment_collection_method sent on subscribe (automatic, remittance, prepaid or invoice).
    /// Plans without a card on file need a non-automatic method that the site architecture allows.
    /// Defaults to "remittance" when unset.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}
