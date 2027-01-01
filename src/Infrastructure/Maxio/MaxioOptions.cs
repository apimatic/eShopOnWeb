namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Optional. How new subscriptions are collected when no payment method is captured: <c>remittance</c> (default,
    /// Relationship Invoicing sites) or <c>invoice</c> (legacy statement-based sites).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";
}
