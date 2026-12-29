using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Values come from user-secrets / environment, never from source.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional plan handle used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Payment collection method sent on subscribe (the catalog's plans need no card, so invoice-style
    /// collection is used by default). Valid values depend on the site's billing architecture:
    /// remittance | automatic | prepaid (Relationship Invoicing) or invoice | automatic (statements).
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt timeout for Maxio calls, seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one endpoint operation (all Maxio calls it makes), seconds.</summary>
    public int OperationBudgetSeconds { get; set; } = 30;
}
