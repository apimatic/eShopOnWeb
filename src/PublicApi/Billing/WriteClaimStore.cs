using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims a write before it is sent to the billing system. The claim is a row whose primary key refuses a
/// second concurrent claim; it survives the process, so a crash leaves a claim that expires after
/// <see cref="Expiry"/>.
/// </summary>
public class WriteClaimStore
{
    public static readonly TimeSpan Expiry = TimeSpan.FromMinutes(5);

    private readonly CatalogContext _db;

    public WriteClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim or throws a 409 BillingException when somebody else holds it.</summary>
    public async Task ClaimAsync(string key, CancellationToken ct)
    {
        if (await TryInsertAsync(key, ct))
            return;

        // Somebody holds it. A claim older than Expiry belongs to a crashed process: take it over.
        var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
        if (existing != null && DateTime.UtcNow - existing.ClaimedAtUtc > Expiry)
        {
            try
            {
                _db.MaxioWriteClaims.Remove(new MaxioWriteClaim { ClaimKey = key, ClaimedAtUtc = existing.ClaimedAtUtc });
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // somebody else took it over first
            }
            _db.ChangeTracker.Clear();
            if (await TryInsertAsync(key, ct))
                return;
        }

        throw new BillingException(409, "The same change is already in progress; wait for it to finish.");
    }

    public async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (claim != null)
            {
                _db.MaxioWriteClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (DbUpdateException)
        {
            // already gone
        }
    }

    private async Task<bool> TryInsertAsync(string key, CancellationToken ct)
    {
        try
        {
            _db.MaxioWriteClaims.Add(new MaxioWriteClaim { ClaimKey = key, ClaimedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException) // primary key refused the second claim
        {
            _db.ChangeTracker.Clear();
            return false;
        }
        catch (InvalidOperationException) // a tracked duplicate key (same context)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }
}
