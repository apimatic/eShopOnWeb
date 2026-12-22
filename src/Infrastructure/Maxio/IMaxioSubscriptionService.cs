using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The eShopOnWeb-facing subscription flow on top of the Maxio transport.
/// Maxio is the billing system of record: nothing is cached or mirrored locally, and every
/// operation is keyed off a deterministic reference derived from the caller's identity, so the
/// same shopper never ends up with two Maxio customers or two subscriptions for one plan.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the plans offered by the configured Maxio product family.</summary>
    Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls <paramref name="subscriber"/> in <paramref name="planHandle"/>, creating the Maxio
    /// customer if needed and returning the resulting subscription. Safe to call repeatedly: an
    /// existing live subscription for that plan is returned instead of creating another.
    /// </summary>
    Task<MaxioSubscription> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription belonging to the shopper, terminated ones included.</summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default);
}

/// <summary>
/// The caller, as identified by the JWT on the request. <see cref="Key"/> is the stable
/// per-shopper identifier every Maxio reference is derived from.
/// </summary>
public sealed class Subscriber
{
    public required string Key { get; init; }

    public required string Email { get; init; }

    public string? FirstName { get; init; }

    public string? LastName { get; init; }
}