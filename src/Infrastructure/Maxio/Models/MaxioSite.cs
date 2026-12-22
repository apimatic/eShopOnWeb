namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Subset of the spec's Site schema (maxio-spec/maxio/components/schemas/Site.yaml) consumed
/// by eShopOnWeb: the billing architecture determines which payment collection methods are
/// valid when creating subscriptions (see the spec's Collection-Method schema).
/// </summary>
public class MaxioSite
{
    /// <summary>Whether the site runs the Relationship Invoicing architecture.</summary>
    public bool RelationshipInvoicingEnabled { get; set; }

    /// <summary>The site's default payment collection method (e.g. automatic).</summary>
    public string? DefaultPaymentCollectionMethod { get; set; }
}