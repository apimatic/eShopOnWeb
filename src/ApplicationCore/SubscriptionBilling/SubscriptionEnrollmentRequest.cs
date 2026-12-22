namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// Everything needed to idempotently enroll an application user onto a plan:
/// the caller's stable identity (used as the billing-system customer reference)
/// plus profile data for customer creation, and the plan to subscribe to.
/// </summary>
public class SubscriptionEnrollmentRequest
{
    /// <summary>Stable, unique application-side identifier for the customer (e.g. the eShopOnWeb user name).</summary>
    public string CustomerReference { get; init; } = string.Empty;

    public string CustomerEmail { get; init; } = string.Empty;
    public string CustomerFirstName { get; init; } = string.Empty;
    public string CustomerLastName { get; init; } = string.Empty;

    /// <summary>Handle of the plan (billing-system product) to subscribe to.</summary>
    public string PlanHandle { get; init; } = string.Empty;
}