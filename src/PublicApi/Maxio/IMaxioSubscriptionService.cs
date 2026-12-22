using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb subscription flow against Maxio:
/// plan discovery, idempotent customer provisioning, and subscription enrollment.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscribable plans (non-archived products) of the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given user reference (idempotent),
    /// then subscribes them to the requested plan. If the user already has a live
    /// subscription to the same plan, that subscription is returned instead of
    /// creating a duplicate (double-click safe).
    /// </summary>
    Task<MaxioSubscribeResult> SubscribeAsync(MaxioSubscribeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions for the given user reference. Returns an empty list
    /// when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default);
}

/// <summary>
/// Input for <see cref="IMaxioSubscriptionService.SubscribeAsync"/>.
/// Exactly one of PlanHandle / PlanId identifies the plan.
/// </summary>
public class MaxioSubscribeRequest
{
    /// <summary>Unique application identifier of the subscriber (the authenticated user name), used as the Maxio customer reference.</summary>
    public string UserReference { get; set; } = string.Empty;

    /// <summary>Plan handle (e.g. "eshop-pro").</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Plan id, alternative to PlanHandle.</summary>
    public long? PlanId { get; set; }

    /// <summary>Email used to provision the Maxio customer when it does not exist yet.</summary>
    public string? Email { get; set; }
}

/// <summary>
/// Result of a subscribe operation. <see cref="CreatedNew"/> is false when an existing
/// live subscription to the same plan was found and returned (idempotent replay).
/// </summary>
public class MaxioSubscribeResult
{
    public MaxioSubscribeResult(MaxioSubscription subscription, MaxioCustomer customer, bool createdNew)
    {
        Subscription = subscription;
        Customer = customer;
        CreatedNew = createdNew;
    }

    public MaxioSubscription Subscription { get; }
    public MaxioCustomer Customer { get; }
    public bool CreatedNew { get; }
}