namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
public class SubscriptionResult
{
    public SubscriptionInfo Subscription { get; init; } = new();

    /// <summary>
    /// <c>true</c> when a new subscription was created; <c>false</c> when the
    /// caller already had a subscription to the requested plan and the existing
    /// one was returned instead (idempotent re-subscribe).
    /// </summary>
    public bool WasCreated { get; init; }
}