using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>The outcome of trying to claim an operation.</summary>
public sealed record ClaimAttempt(bool Acquired, OperationClaim Claim);

/// <summary>
/// Durable, store-enforced claims on money-moving operations. Every claim write is saved immediately, before the
/// provider is called.
/// </summary>
public interface IOperationClaimStore
{
    /// <summary>
    /// Inserts the claim. When a claim with the same key already exists the store refuses the insert and the
    /// existing claim is returned with <see cref="ClaimAttempt.Acquired"/> = false.
    /// </summary>
    Task<ClaimAttempt> TryClaimAsync(OperationClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// Takes over an unknown or abandoned claim (optimistic concurrency): exactly one concurrent caller wins.
    /// </summary>
    Task<bool> TryTakeOverAsync(OperationClaim claim, CancellationToken cancellationToken);

    Task CompleteAsync(OperationClaim claim, string? resultReference, CancellationToken cancellationToken);

    Task MarkUnknownAsync(OperationClaim claim, CancellationToken cancellationToken);

    /// <summary>Deletes the claim after the provider definitely refused the operation, so it may be retried.</summary>
    Task ReleaseAsync(OperationClaim claim, CancellationToken cancellationToken);

    Task<IReadOnlyList<OperationClaim>> ListByScopeAsync(string scope, CancellationToken cancellationToken);
}
