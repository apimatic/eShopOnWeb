namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// The write to the billing provider that a <see cref="BillingClaim"/> guards.
/// </summary>
public enum BillingClaimKind
{
    Customer = 0,
    Subscription = 1
}
