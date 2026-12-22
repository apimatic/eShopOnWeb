using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

/// <summary>
/// Application service for the eShopOnWeb ↔ Maxio subscription capability. Owns the
/// identity mapping (eShopOnWeb user ↔ Maxio customer) and the idempotent enrollment flow.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Lists the subscribable plans (products) of the configured product family.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists the billable components (add-ons) of the configured product family.</summary>
    Task<IReadOnlyList<MaxioComponent>> ListComponentsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user and enrolls them in a
    /// plan. Idempotent: repeated calls for the same user and plan return the existing
    /// subscription (Created = false) instead of creating duplicates.
    /// </summary>
    Task<SubscriptionOutcome> SubscribeAsync(
        string userName,
        string? planHandle,
        IReadOnlyList<SubscriptionComponentSelection>? components,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions of the given eShopOnWeb user. Returns an empty list when the
    /// user has no Maxio customer yet (read-only operation; never creates one).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}

/// <summary>Result of an enroll operation: the subscription plus whether it was just created.</summary>
public class SubscriptionOutcome
{
    public required bool Created { get; init; }

    public required MaxioSubscription Subscription { get; init; }
}

/// <summary>A component requested at signup, by handle, with an optional quantity.</summary>
public class SubscriptionComponentSelection
{
    public required string Handle { get; init; }

    public decimal? Quantity { get; init; }
}

/// <summary>Raised when a request is well-formed but cannot be fulfilled (bad plan/component references, missing configuration input).</summary>
public class SubscriptionValidationException : System.Exception
{
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionValidationException(IEnumerable<string> errors)
        : base(string.Join(" ", errors))
    {
        Errors = new List<string>(errors);
    }
}

/// <summary>Raised when the authenticated eShopOnWeb user cannot be resolved.</summary>
public class SubscriptionUserNotFoundException : System.Exception
{
    public SubscriptionUserNotFoundException(string message) : base(message)
    {
    }
}