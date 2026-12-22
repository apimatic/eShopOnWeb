namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// Outcome of an enrollment: the customer, the resulting subscription, and whether
/// the subscription was newly created (true) or an existing one was reused (false).
/// </summary>
public class SubscriptionEnrollmentResult
{
    public required BillingCustomer Customer { get; init; }
    public required BillingSubscription Subscription { get; init; }
    public bool Created { get; init; }
}