using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Stores a claim before a write reaches Maxio. The primary key rejects a second
/// caller for the same request before either reaches the provider.
/// </summary>
public sealed class BillingClaimStore
{
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<BillingRequestClaim> ClaimAsync(
        string claimKey,
        string operation,
        string callerId,
        string? reference,
        CancellationToken cancellationToken)
    {
        var existing = await _db.BillingRequestClaims.FindAsync(new object?[] { claimKey }, cancellationToken);
        if (existing is not null)
        {
            throw new BillingException(409, "A matching billing request has already been submitted.");
        }

        var claim = new BillingRequestClaim
        {
            ClaimKey = claimKey,
            Operation = operation,
            CallerId = callerId,
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.BillingRequestClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "A matching billing request has already been submitted.");
        }
        catch (InvalidOperationException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw new BillingException(409, "A matching billing request has already been submitted.");
        }

        return claim;
    }

    public async Task CompleteAsync(BillingRequestClaim claim, string? providerResult, CancellationToken cancellationToken)
    {
        claim.ProviderResult = providerResult;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(BillingRequestClaim claim, CancellationToken cancellationToken)
    {
        _db.BillingRequestClaims.Remove(claim);
        await _db.SaveChangesAsync(cancellationToken);
    }
}
