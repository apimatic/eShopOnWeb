namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Remembers facts about the Maxio site that do not change while the app runs. Register as a singleton.
/// </summary>
public class MaxioSiteCache
{
    /// <summary>The collection method that invoices the customer instead of charging a stored card.</summary>
    public string? InvoiceCollectionMethod { get; set; }
}
