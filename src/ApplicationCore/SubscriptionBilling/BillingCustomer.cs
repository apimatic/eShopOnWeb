namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// A customer as known by the billing system of record, vendor-neutral projection.
/// </summary>
public class BillingCustomer
{
    public long Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string? Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}