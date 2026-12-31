using System;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable claims that stop the same billing write from being sent twice, across requests and hosts.
/// Operations take no cancellation token: a claim must not be left behind because a caller disconnected.
/// </summary>
public interface IBillingClaimStore
{
    /// <summary>Inserts a claim. If the reference is already claimed, returns the existing claim with <c>Acquired</c> false.</summary>
    Task<(BillingClaim Claim, bool Acquired)> TryAcquireAsync(string reference);

    /// <summary>Takes over a stale claim. Returns null when another request got there first.</summary>
    Task<BillingClaim?> TryTakeOverAsync(BillingClaim staleClaim);

    Task CompleteAsync(BillingClaim claim, string providerId);

    Task MarkOutcomeUnknownAsync(BillingClaim claim);

    /// <summary>Removes the claim after the provider refused the write, so that it can be attempted again.</summary>
    Task ReleaseAsync(BillingClaim claim);
}
