
namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey). Never commit; use user-secrets / environment.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain (Maxio:Subdomain). Not needed when BaseUrl is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family holding the plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional verbatim API base address override (Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional: plan handle used when a subscribe request names none (Maxio:DefaultPlanHandle).</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// How subscriptions are billed when no payment method is captured (Maxio:PaymentCollectionMethod):
    /// remittance (default; Relationship Invoicing sites) or invoice (legacy Statements sites).
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Per-attempt HTTP timeout, seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total budget for one endpoint call (all Maxio calls it makes), seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 30;
}
