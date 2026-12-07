using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioClaimStore
{
    private readonly CatalogContext _db;

    public MaxioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<MaxioOperationClaim> AcquireAsync(string key, TimeSpan ttl, string? reference, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await _db.MaxioOperationClaims.FindAsync(key);
        if (existing is not null)
        {
            if (existing.Status == MaxioOperationClaimStatus.Completed || existing.ExpiresAt <= now)
            {
                _db.MaxioOperationClaims.Remove(existing);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                throw new MaxioClaimConflictException("A matching Maxio request is already in progress.");
            }
        }

        var claim = new MaxioOperationClaim
        {
            ClaimKey = key,
            CreatedAt = now,
            ExpiresAt = now.Add(ttl),
            Status = MaxioOperationClaimStatus.Pending,
            Reference = reference
        };

        _db.MaxioOperationClaims.Add(claim);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new MaxioClaimConflictException("A matching Maxio request is already in progress.");
        }
        catch (InvalidOperationException)
        {
            throw new MaxioClaimConflictException("A matching Maxio request is already in progress.");
        }

        return claim;
    }

    public async Task CompleteAsync(MaxioOperationClaim claim, string? reference, CancellationToken ct)
    {
        claim.Status = MaxioOperationClaimStatus.Completed;
        claim.Reference = reference ?? claim.Reference;
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkUnknownAsync(MaxioOperationClaim claim, string? reference, CancellationToken ct)
    {
        claim.Status = MaxioOperationClaimStatus.Unknown;
        claim.Reference = reference ?? claim.Reference;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(MaxioOperationClaim claim, CancellationToken ct)
    {
        _db.MaxioOperationClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }
}
