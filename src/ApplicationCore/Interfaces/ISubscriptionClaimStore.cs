using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <param name="Acquired">True when the caller now holds the claim.</param>
/// <param name="Claim">The caller's claim when acquired, otherwise the one that is in the way.</param>
public record ClaimAttempt(bool Acquired, SubscriptionClaim Claim);

public interface ISubscriptionClaimStore
{
    /// <summary>Atomically takes the shopper's claim, or reports who holds it.</summary>
    Task<ClaimAttempt> TryAcquireAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    /// <summary>Saves a change to a claim the caller still holds.</summary>
    Task UpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    /// <summary>Removes the claim unless it has since changed hands.</summary>
    Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken);
}
