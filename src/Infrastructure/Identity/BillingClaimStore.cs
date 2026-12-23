using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class BillingClaimStore(AppIdentityDbContext db)
{
    public async Task<bool> TryClaimAsync(string reference, string siteKey, int? customerId, CancellationToken token)
    {
        var claim = new BillingClaim { Reference = reference, SiteKey = siteKey, CustomerId = customerId };
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(token);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Reference == reference, token))
                throw;
            return false;
        }
    }

    public async Task CompleteAsync(string reference, int providerId, CancellationToken token)
    {
        var claim = await db.BillingClaims.FindAsync([reference], token);
        if (claim is { ProviderId: null })
        {
            claim.ProviderId = providerId;
            await db.SaveChangesAsync(token);
        }
    }

    public async Task ReleaseAsync(string reference, CancellationToken token)
    {
        var claim = await db.BillingClaims.FindAsync([reference], token);
        if (claim is { ProviderId: null })
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(token);
        }
    }
}
