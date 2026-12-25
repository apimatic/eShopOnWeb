using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionOperationClaim(bool Acquired, SubscriptionOperation Operation);

public interface ISubscriptionOperationLedger
{
    // Call the remote service only when Acquired is true. No existing claim is retried.
    Task<SubscriptionOperationClaim> ClaimAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken = default);
    Task<SubscriptionOperation?> GetAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken = default);
    Task CompleteAsync(Guid operationId, string remoteSubscriptionId, CancellationToken cancellationToken = default);
    Task MarkOutcomeUnknownAsync(Guid operationId, CancellationToken cancellationToken = default);
}
