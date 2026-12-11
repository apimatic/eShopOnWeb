using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable, atomic claims that stop the same billing write from being requested twice
/// (double-click, client retry, two instances racing).
/// </summary>
public interface IBillingClaimStore
{
    /// <summary>
    /// Inserts the claim (insert-or-fail on its primary key). When the key already exists, the existing claim
    /// is inspected: a <see cref="BillingClaimState.Completed"/> claim is returned as such; an
    /// <see cref="BillingClaimState.Unknown"/> claim, or a <see cref="BillingClaimState.Claimed"/> claim older than
    /// <paramref name="lease"/>, is taken over atomically (optimistic concurrency); anything else is in progress.
    /// </summary>
    Task<ClaimAcquisition> TryAcquireAsync(string key, string userKey, string kind, string reference, TimeSpan lease, CancellationToken cancellationToken);

    Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingClaim>> ListUnknownAsync(string userKey, CancellationToken cancellationToken);

    Task CompleteAsync(BillingClaim claim, int externalId, CancellationToken cancellationToken);

    Task MarkUnknownAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>Deletes the claim so a later request may try again (the provider refused or definitely did not act).</summary>
    Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken);
}

public enum ClaimAcquisitionStatus
{
    /// <summary>This caller holds the claim and may proceed to the provider.</summary>
    Acquired,

    /// <summary>The write already completed; <see cref="ClaimAcquisition.Claim"/> carries the provider id.</summary>
    AlreadyCompleted,

    /// <summary>Another request holds a live claim for the same write.</summary>
    InProgress,
}

/// <param name="TookOverUnknown">True when an <see cref="BillingClaimState.Unknown"/> claim was taken over: until the
/// provider is re-read, the write may still exist, so a failure must put the claim back to Unknown, not release it.</param>
public sealed record ClaimAcquisition(ClaimAcquisitionStatus Status, BillingClaim Claim, bool TookOverUnknown = false);
