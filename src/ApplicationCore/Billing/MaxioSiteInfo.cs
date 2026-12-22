namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Subset of Maxio site settings needed to choose a subscription payment collection method.
/// </summary>
public class MaxioSiteInfo
{
    public bool RelationshipInvoicingEnabled { get; set; }
    public string? DefaultPaymentCollectionMethod { get; set; }
}