using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingClaimStore(CatalogContext db, IOptions<MaxioSettings> options)
{
    public string SiteKey { get; } = Digest(options.Value.Subdomain.ToLowerInvariant());
    public string OwnerKey(string userId) => "eshop-c-" + Digest(SiteKey, userId);
    public string EnrollmentKey(string ownerKey, string planHandle) => "eshop-s-" + Digest(ownerKey, planHandle);

    public BillingClaim NewClaim(string owner, string? plan = null, int? customerId = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new()
        {
            Reference = plan is null ? owner : EnrollmentKey(owner, plan),
            SiteKey = SiteKey, OwnerKey = owner, PlanHandle = plan, CustomerId = customerId,
            CreatedAt = now, NextCheckAt = now.AddSeconds(30)
        };
    }

    public Task<BillingClaim?> FindAsync(string key, CancellationToken ct) => db.BillingClaims.AsNoTracking()
        .SingleOrDefaultAsync(x => x.Reference == key, ct);

    public async Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            db.BillingClaims.Add(claim);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await FindAsync(claim.Reference, ct) is not null) return false;
            throw;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await FindAsync(claim.Reference, ct) is not null) return false;
            throw;
        }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    public async Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        if (claim.ProviderId == providerId) return;
        if (claim.ProviderId is not null) throw MaxioBillingGateway.BadResponse();
        db.Attach(claim);
        claim.ProviderId = providerId;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(claim).State = EntityState.Detached;
            if ((await FindAsync(claim.Reference, ct))?.ProviderId != providerId) throw;
        }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.Remove(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* The outcome was already settled by a concurrent reconciliation. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    public async Task DeferAsync(BillingClaim claim, CancellationToken ct)
    {
        db.Attach(claim);
        claim.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(5);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* A concurrent request already settled the claim. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    public Task<List<BillingClaim>> PendingForAsync(string owner, CancellationToken ct) => db.BillingClaims.AsNoTracking()
        .Where(x => x.SiteKey == SiteKey && x.OwnerKey == owner && x.ProviderId == null).ToListAsync(ct);

    public Task<List<BillingClaim>> DueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return db.BillingClaims.AsNoTracking().Where(x => x.SiteKey == SiteKey && x.ProviderId == null && x.NextCheckAt <= now)
            .OrderBy(x => x.NextCheckAt).ThenBy(x => x.Reference).Take(20).ToListAsync(ct);
    }

    private static string Digest(params string[] parts) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)))).ToLowerInvariant();
}
