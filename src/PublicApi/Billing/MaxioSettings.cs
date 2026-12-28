using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the "Maxio:" configuration section. Secrets come from user-secrets / environment, never from files in the repo.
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

    /// <summary>
    /// How new subscriptions are collected. Plans take no card, so the default is invoice-style "remittance" (a card-less
    /// "automatic" subscription is refused by Maxio when a balance is due). Use "invoice" on statement-architecture sites.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>Total time budget for one inbound request's Maxio calls.</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Per-attempt timeout of the SDK.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(25);
}
