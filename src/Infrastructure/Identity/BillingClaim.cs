using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable write claim, not a local copy of a customer or subscription.
public sealed class BillingClaim
{
    public string Reference { get; set; } = null!;
    public string OwnerScope { get; set; } = null!;
    public string? PlanHandle { get; set; }
    public int? ProviderId { get; set; }
}

public sealed class BillingClaimStore(AppIdentityDbContext db)
{
    public async Task<BillingClaim?> TryClaimAsync(string reference, string ownerScope, string? planHandle,
        CancellationToken cancellationToken)
    {
        var claim = new BillingClaim { Reference = reference, OwnerScope = ownerScope, PlanHandle = planHandle };
        db.Set<BillingClaim>().Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (Exception exception) when (exception is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } }
            || (db.Database.IsInMemory() && exception is ArgumentException))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.Set<BillingClaim>().AsNoTracking().AnyAsync(row => row.Reference == reference, cancellationToken))
                return null;
            throw;
        }
        finally
        {
            db.Entry(claim).State = EntityState.Detached;
        }
    }

    public Task<BillingClaim[]> PendingAsync(string ownerScope, CancellationToken cancellationToken) =>
        db.Set<BillingClaim>().AsNoTracking().Where(row => row.OwnerScope == ownerScope && row.ProviderId == null)
            .ToArrayAsync(cancellationToken);

    public async Task CompleteAsync(string reference, int providerId, CancellationToken cancellationToken)
    {
        var claim = await db.Set<BillingClaim>().SingleOrDefaultAsync(row => row.Reference == reference, cancellationToken);
        if (claim is null) return;
        if (claim.ProviderId.HasValue && claim.ProviderId != providerId)
            throw new InvalidOperationException("Billing claim resolved to a different provider record.");
        claim.ProviderId = providerId;
        await SaveTransitionAsync(claim, cancellationToken);
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        db.Set<BillingClaim>().Remove(claim);
        await SaveTransitionAsync(claim, cancellationToken);
    }

    private async Task SaveTransitionAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { /* A concurrent positive reconciliation won. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }
}
