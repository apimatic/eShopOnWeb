using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Subscription billing operations against Maxio (Advanced Billing), the billing system of
/// record. Implementations must be safe to call repeatedly: subscribing twice to the same
/// plan returns the existing subscription, and ensuring a Maxio customer exists for an
/// eShopOnWeb user never creates duplicates.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscribable plans (Maxio products) in the configured product family,
    /// excluding archived products.
    /// </summary>
    Task<IReadOnlyList<MaxioPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given user reference, then ensures the user
    /// has a subscription to the requested plan. If a non-terminal subscription to that plan
    /// already exists it is returned unchanged (Created = false); otherwise a new subscription
    /// is created (Created = true).
    /// </summary>
    /// <exception cref="MaxioPlanNotFoundException">The plan handle is not in the configured family.</exception>
    Task<MaxioSubscribeResult> SubscribeAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions (any state) for the customer identified by the given
    /// eShopOnWeb user reference. Returns an empty list when no Maxio customer exists yet.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}