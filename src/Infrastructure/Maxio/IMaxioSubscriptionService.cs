using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>A subscription plan offered by the configured Maxio product family.</summary>
/// <param name="Product">The Maxio product backing the plan.</param>
/// <param name="PricePoints">The plan's non-archived price points.</param>
public sealed record SubscriptionPlanInfo(MaxioProduct Product, IReadOnlyList<MaxioPricePoint> PricePoints);

/// <summary>
/// Everything needed to subscribe a shopper to a plan.
/// </summary>
/// <param name="CustomerReference">Stable identifier of the shopper in this app; used as the Maxio customer reference.</param>
/// <param name="Email">Shopper email (required by Maxio when creating the customer).</param>
/// <param name="FirstName">Shopper first name (required by Maxio when creating the customer).</param>
/// <param name="LastName">Shopper last name (required by Maxio when creating the customer).</param>
/// <param name="ProductId">Optional Maxio product id of the plan to subscribe to.</param>
/// <param name="ProductHandle">Optional Maxio product handle of the plan to subscribe to (takes precedence over <see cref="ProductId"/>).</param>
/// <param name="PricePointHandle">Optional handle of a specific price point of the plan.</param>
public sealed record SubscribeCommand(
    string CustomerReference,
    string Email,
    string FirstName,
    string LastName,
    long? ProductId = null,
    string? ProductHandle = null,
    string? PricePointHandle = null);

/// <summary>
/// The outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The resulting subscription (newly created or the shopper's existing one).</param>
/// <param name="Created">True when a new subscription was created; false when an existing live subscription was returned (idempotent re-submit).</param>
public sealed record SubscriptionOutcome(MaxioSubscription Subscription, bool Created);

/// <summary>
/// High-level, idempotent subscription operations on top of <see cref="IMaxioBillingClient"/>.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscribable plans (products) of the configured product family, together
    /// with their price points.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes a shopper to a plan: ensures the Maxio customer exists (idempotently),
    /// then either returns the shopper's existing live subscription for the plan or creates
    /// a new one. A double-click therefore never creates two customers or two subscriptions.
    /// </summary>
    /// <exception cref="MaxioPlanNotFoundException">The plan or price point does not exist (or is archived).</exception>
    Task<SubscriptionOutcome> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions of the customer identified by the given reference.
    /// Returns an empty list when the shopper has no Maxio customer (yet).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}