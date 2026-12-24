using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class BillingClaimStore(DbContextOptions<CatalogContext> options, BillingReferences references)
{
    private IQueryable<BillingClaim> Claims(CatalogContext db) => db.Set<BillingClaim>().AsNoTracking()
        .Where(c => c.Destination == references.Destination);

    public async Task<BillingClaim?> FindAsync(string reference, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await Claims(db).SingleOrDefaultAsync(c => c.Reference == reference, ct);
    }

    public async Task<bool> HasPendingAsync(string userId, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        return await Claims(db).AnyAsync(c => c.UserId == userId && c.Phase != ClaimPhase.Confirmed, ct);
    }

    public async Task<List<BillingClaim>> DueAsync(CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        var now = DateTimeOffset.UtcNow;
        return await Claims(db).Where(c => c.Phase != ClaimPhase.Confirmed && c.CheckAfter <= now)
            .OrderBy(c => c.CheckAfter).Take(20).ToListAsync(ct);
    }

    // Isolate the insert: never reuse a context with a failed Added entry, or
    // treat arbitrary SaveChanges failures as a competing request.
    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        await using var db = new CatalogContext(options);
        db.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException update && IsSqlDuplicate(update)
            || e is ArgumentException && db.Database.IsInMemory())
        {
            if (await FindAsync(claim.Reference, ct) == null) throw;
            return false;
        }
    }

    private static bool IsSqlDuplicate(DbUpdateException e) =>
        e.InnerException is SqlException { Number: 2627 or 2601 };

    // Attempt and phase are both concurrency tokens. A stale worker cannot
    // delete a dispatched write, or overwrite a newer attempt for the same key.
    public async Task ChangeAsync(BillingClaim claim, ClaimPhase? phase, CancellationToken ct, int? providerId = null)
    {
        await using var db = new CatalogContext(options);
        db.Attach(claim);
        if (phase == null) db.Remove(claim);
        else
        {
            claim.Phase = phase.Value;
            claim.ProviderId = providerId;
            var age = DateTimeOffset.UtcNow - claim.StartedAt;
            claim.CheckAfter = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(age.TotalMinutes, 1, 60));
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new BillingException(BillingFailure.Pending);
        }
    }
}
