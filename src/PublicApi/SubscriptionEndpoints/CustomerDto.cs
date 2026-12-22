namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The Maxio customer record that backs the authenticated user's subscriptions.
/// </summary>
public class CustomerDto
{
    /// <summary>Numeric id of the customer in Maxio.</summary>
    public long Id { get; set; }

    /// <summary>
    /// The eShopOnWeb account identifier this customer is linked to (Maxio customer
    /// reference — unique per the Maxio specification).
    /// </summary>
    public string Reference { get; set; } = string.Empty;

    public string? Email { get; set; }
}