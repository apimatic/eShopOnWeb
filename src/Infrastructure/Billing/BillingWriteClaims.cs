using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class BillingWriteClaims(AppIdentityDbContext db)
{
    public async Task<BillingWriteClaim?> TryAddAsync(string key, CancellationToken cancellationToken)
    {
        if (await db.BillingWriteClaims.AnyAsync(claim => claim.Key == key, cancellationToken))
        {
            return null;
        }

        var claim = new BillingWriteClaim { Key = key };
        db.BillingWriteClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return claim;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(claim).State = EntityState.Detached;
            return null;
        }
    }

    public async Task ConfirmAsync(string key, int providerId, CancellationToken cancellationToken)
    {
        var claim = await db.BillingWriteClaims.FindAsync(new object[] { key }, cancellationToken);
        if (claim is null)
        {
            return;
        }

        claim.ProviderId = providerId;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(BillingWriteClaim claim, CancellationToken cancellationToken)
    {
        db.BillingWriteClaims.Remove(claim);
        await db.SaveChangesAsync(cancellationToken);
    }
}
