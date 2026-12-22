namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Outcome of a subscribe operation. <see cref="AlreadyEnrolled"/> is true when the shopper was
/// already enrolled in the plan (idempotent repeat of the same subscribe call) and the existing
/// subscription is returned instead of creating a new one.
/// </summary>
public class SubscriptionEnrollmentResult
{
    public SubscriptionEnrollmentResult(CustomerSubscription subscription, bool alreadyEnrolled)
    {
        Subscription = subscription;
        AlreadyEnrolled = alreadyEnrolled;
    }

    public CustomerSubscription Subscription { get; }

    public bool AlreadyEnrolled { get; }
}