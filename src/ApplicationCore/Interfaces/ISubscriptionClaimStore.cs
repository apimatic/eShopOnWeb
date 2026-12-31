using System;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Persists <see cref="SubscriptionClaim"/>s. Deliberately takes no cancellation token: recording the
/// state of an enrollment must not be abandoned because a client disconnected.
/// </summary>
public interface ISubscriptionClaimStore
{
    /// <returns>False when a claim for the same customer reference already exists.</returns>
    Task<bool> TryAddAsync(SubscriptionClaim claim);

    Task<SubscriptionClaim?> FindAsync(string customerReference);

    /// <summary>Saves changes to a claim.</summary>
    /// <returns>False when the claim was released or taken over since it was read.</returns>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim);

    /// <summary>Takes over an abandoned or settled claim. Only one of several concurrent callers succeeds.</summary>
    Task<bool> TryTakeOverAsync(SubscriptionClaim claim, string planHandle, DateTimeOffset now);

    /// <summary>Removes the claim unless someone else has since taken it over.</summary>
    Task ReleaseAsync(SubscriptionClaim claim);
}
