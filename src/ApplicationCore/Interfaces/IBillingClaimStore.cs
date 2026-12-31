using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>Inserts the claim. Returns false when somebody already holds it.</summary>
    Task<bool> TryAcquireAsync(BillingClaim claim);

    /// <summary>Reads the current state of a claim, bypassing anything already loaded.</summary>
    Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>The user's claims whose outcome is not settled yet.</summary>
    Task<IReadOnlyList<BillingClaim>> ListOpenAsync(string ownerReference, CancellationToken cancellationToken);

    /// <summary>Changes the status. Returns false when somebody else changed or removed the claim first.</summary>
    Task<bool> TrySetStatusAsync(BillingClaim claim, BillingClaimStatus status);

    /// <summary>Removes the claim. Returns false when somebody else changed or removed it first.</summary>
    Task<bool> TryReleaseAsync(BillingClaim claim);
}
