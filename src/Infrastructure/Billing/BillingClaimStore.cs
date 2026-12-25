using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class BillingClaimStore(CatalogContext db)
{
    private DbSet<BillingClaim> Claims => db.Set<BillingClaim>();

    public async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        if (Claims.Local.Any(x => x.Reference == claim.Reference)) return false;
        Claims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException { InnerException: SqlException { Number: 2627 or 2601 } }
            || (db.Database.IsInMemory() && (ex is ArgumentException or DbUpdateException { InnerException: ArgumentException })))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await Claims.AsNoTracking().AnyAsync(x => x.Reference == claim.Reference, ct))
                return false;
            throw;
        }
    }

    public async Task CompleteAsync(string reference, int id, CancellationToken ct)
    {
        var claim = await Claims.FindAsync(new object[] { reference }, ct);
        if (claim != null)
        {
            claim.ProviderId = id;
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        Claims.Remove(claim);
        await db.SaveChangesAsync(ct);
    }

    public async Task RemovePendingAsync(string reference, CancellationToken ct)
    {
        var claim = await Claims.FindAsync(new object[] { reference }, ct);
        if (claim is { ProviderId: null }) await ReleaseAsync(claim, ct);
    }

    public Task<string[]> PendingPlansAsync(string scope, string customer, CancellationToken ct) =>
        Claims.AsNoTracking().Where(x => x.Scope == scope && x.CustomerReference == customer &&
            x.PlanHandle != null && x.ProviderId == null).Select(x => x.PlanHandle!).Distinct().ToArrayAsync(ct);

    public Task<BillingClaim[]> DueAsync(string scope, DateTimeOffset now, CancellationToken ct) =>
        Claims.AsNoTracking().Where(x => x.Scope == scope && x.ProviderId == null && x.NextCheckAt <= now)
            .OrderBy(x => x.NextCheckAt).Take(10).ToArrayAsync(ct);

    public async Task DeferAsync(BillingClaim claim, CancellationToken ct)
    {
        var tracked = await Claims.FindAsync(new object[] { claim.Reference }, ct);
        if (tracked is not { ProviderId: null }) return;
        tracked.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(2);
        await db.SaveChangesAsync(ct);
    }
}
