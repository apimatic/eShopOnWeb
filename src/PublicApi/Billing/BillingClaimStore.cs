using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Takes a claim (a row with a primary key) before a Maxio write; the store refuses the second claim.
/// Uses its own scope so it never disturbs the request's change tracker.
/// </summary>
public class BillingClaimStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);
    private readonly IServiceScopeFactory _scopeFactory;

    public BillingClaimStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<ClaimHandle> AcquireAsync(string key)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            try
            {
                db.BillingClaims.Add(new BillingClaim { Key = key, ExpiresAt = DateTimeOffset.UtcNow.Add(Ttl) });
                await db.SaveChangesAsync();
                return new ClaimHandle(this, key);
            }
            catch (DbUpdateException)
            {
                // the primary key refused the claim: an earlier claim exists; only a stale one may be taken over
                db.ChangeTracker.Clear();
                var existing = await db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
                if (existing is null || existing.ExpiresAt >= DateTimeOffset.UtcNow)
                {
                    if (existing is null) continue;
                    throw new BillingException(409, "The same operation is already in progress. Try again shortly.");
                }
                db.BillingClaims.Remove(existing);
                try { await db.SaveChangesAsync(); } catch (DbUpdateException) { /* someone else took it over */ }
            }
        }
        throw new BillingException(409, "The same operation is already in progress. Try again shortly.");
    }

    internal async Task ReleaseAsync(string key)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.BillingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        db.BillingClaims.Remove(row);
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { }
    }

    public sealed class ClaimHandle
    {
        private readonly BillingClaimStore _store;
        public string Key { get; }

        internal ClaimHandle(BillingClaimStore store, string key)
        {
            _store = store;
            Key = key;
        }

        public Task ReleaseAsync() => _store.ReleaseAsync(Key);
    }
}
