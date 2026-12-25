using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingClaims(CatalogContext db, IOptions<MaxioSettings> settings)
{
    // Provider references are stable across app restarts, credential rotation and catalog re-seeding.
    private string SiteScope { get; } = Digest(settings.Value.Subdomain.ToLowerInvariant());

    public BillingClaim Create(string userId, string? plan = null, int? customerId = null) => new()
    {
        Reference = (plan is null ? "eshop-c-" : "eshop-s-") + Digest(SiteScope, userId, plan),
        SiteScope = SiteScope, UserId = userId, PlanHandle = plan, CustomerId = customerId,
        NextCheckAt = DateTimeOffset.UtcNow.AddSeconds(30)
    };

    public async Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } } ||
                                  (db.Database.IsInMemory() && e is ArgumentException))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Reference == claim.Reference, ct))
                throw;
            return false;
        }
    }

    public Task<BillingClaim?> FindAsync(string reference, CancellationToken ct) =>
        db.BillingClaims.SingleOrDefaultAsync(c => c.Reference == reference, ct);

    public Task<string[]> PendingPlansAsync(string userId, CancellationToken ct) => db.BillingClaims.AsNoTracking()
        .Where(c => c.SiteScope == SiteScope && c.UserId == userId && c.ResourceId == null && c.PlanHandle != null)
        .Select(c => c.PlanHandle!).ToArrayAsync(ct);

    public Task<BillingClaim[]> DueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return db.BillingClaims.Where(c => c.SiteScope == SiteScope && c.ResourceId == null && c.NextCheckAt <= now)
            .OrderBy(c => c.NextCheckAt).Take(10).ToArrayAsync(ct);
    }

    public async Task ResolveAsync(BillingClaim claim, int? id, CancellationToken ct)
    {
        claim.ResourceId = id;
        claim.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(5);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* Another request or the worker settled the same claim. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    public async Task ReleaseAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Remove(claim);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* Never delete a claim that was confirmed concurrently. */ }
        finally { db.Entry(claim).State = EntityState.Detached; }
    }

    private static string Digest(params string?[] values) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values))).ToLowerInvariant();
}
