namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>Outcome of a subscribe request, mapped to HTTP status by the endpoint.</summary>
public enum SubscriptionEnrollmentStatus
{
    /// <summary>A new Maxio subscription was created for the caller.</summary>
    Created = 0,

    /// <summary>The caller was already enrolled in this plan; the existing subscription is reported.</summary>
    AlreadyEnrolled = 1,

    /// <summary>The requested plan is not one this application offers (not a product of the configured family).</summary>
    InvalidPlan = 2,

    /// <summary>Another request is already settling this enrollment; retry shortly.</summary>
    InProgress = 3,

    /// <summary>The billing provider refused or could not be reached; the caller can retry.</summary>
    Failed = 4,
}