using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Application service for the Maxio subscription billing capability: browsable plans,
/// idempotent subscription enrollment, and a caller's subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscribable plans (products) of the configured product family,
    /// excluding archived ones.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user and enrolls them
    /// in the plan identified by <paramref name="productHandle"/>. The whole operation
    /// is idempotent: repeating it (e.g. a double-clicked Subscribe button) never
    /// creates a second customer or a second subscription for the same user + plan.
    /// </summary>
    /// <param name="userName">The authenticated caller's user name (from the JWT).</param>
    /// <param name="email">The caller's email address, used for the Maxio customer record.</param>
    /// <param name="productHandle">The stable API handle of the plan to subscribe to.</param>
    Task<SubscriptionResult> SubscribeAsync(string userName, string? email, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the given eShopOnWeb user, newest first.
    /// Returns an empty list when the user has no Maxio customer (yet).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outcome of a subscription enrollment, including whether the subscription was newly
/// created by this call or already existed (idempotent hit).
/// </summary>
public class SubscriptionResult
{
    public SubscriptionResult(MaxioSubscription subscription, bool wasCreated)
    {
        Subscription = subscription;
        WasCreated = wasCreated;
    }

    public MaxioSubscription Subscription { get; }

    /// <summary>True when this call created the subscription; false when an existing one was returned.</summary>
    public bool WasCreated { get; }
}