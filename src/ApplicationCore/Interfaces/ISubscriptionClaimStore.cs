using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <summary>Atomically claims the reference. Returns null when someone else holds an unexpired claim.</summary>
    Task<SubscriptionClaim?> TryAcquireAsync(string customerReference, TimeSpan lifetime, CancellationToken cancellationToken);

    Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    /// <summary>Keeps the claim, expiring after <paramref name="lifetime"/> from now.</summary>
    Task HoldAsync(SubscriptionClaim claim, TimeSpan lifetime, CancellationToken cancellationToken);
}
