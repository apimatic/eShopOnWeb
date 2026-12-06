using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class ClaimStore
{
    /// <summary>
    /// Writes the claim. The store refuses a second claim for the same key through the primary key
    /// (SQL Server raises DbUpdateException, the in-memory provider an ArgumentException/InvalidOperationException),
    /// so a failed write is checked against the store: a claim already there means the second caller lost.
    /// Returns the claim that already holds the key, or null when this caller now owns it.
    /// </summary>
    public static async Task<BillingClaim?> TryClaimAsync(IRepository<BillingClaim> claims, BillingClaim claim, CancellationToken ct)
    {
        try
        {
            await claims.AddAsync(claim, ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var existing = await claims.FirstOrDefaultAsync(new BillingClaimByKeySpecification(claim.Key), ct);
            if (existing != null) return existing;
            throw;
        }
    }
}
