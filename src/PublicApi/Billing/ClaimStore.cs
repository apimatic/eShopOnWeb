using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims taken before a billing write reaches Maxio. The primary key on the claim table refuses the second
/// concurrent claim; a claim left behind by a crashed or unsettled write expires.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Expiry = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _context;

    public ClaimStore(CatalogContext context)
    {
        _context = context;
    }

    public async Task<Claim> ClaimAsync(string key, CancellationToken ct)
    {
        if (await TryInsertAsync(key, ct))
        {
            return new Claim(this, key);
        }

        // Expire a stale claim, then try exactly once more.
        var cutoff = DateTimeOffset.UtcNow - Expiry;
        var existing = await _context.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing != null && existing.ClaimedAt < cutoff)
        {
            await ReleaseAsync(key);
            if (await TryInsertAsync(key, ct))
            {
                return new Claim(this, key);
            }
        }

        throw new BillingException(409, "The same request is already in progress. Try again shortly.");
    }

    private async Task<bool> TryInsertAsync(string key, CancellationToken ct)
    {
        try
        {
            _context.MaxioClaims.Add(new MaxioClaim { Key = key, ClaimedAt = DateTimeOffset.UtcNow });
            await _context.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is InvalidOperationException)
        {
            // Second claim for the same key (primary key refused it).
            foreach (var entry in _context.ChangeTracker.Entries<MaxioClaim>())
            {
                entry.State = EntityState.Detached;
            }
            return false;
        }
    }

    private static readonly TimeSpan RetainFor = TimeSpan.FromMinutes(30);

    // An unsettled write keeps its claim well past the normal expiry.
    private async Task HoldAsync(string key)
    {
        var entity = await _context.MaxioClaims.FindAsync(key);
        if (entity != null)
        {
            entity.ClaimedAt = DateTimeOffset.UtcNow + RetainFor;
            await _context.SaveChangesAsync();
        }
    }

    private async Task ReleaseAsync(string key)
    {
        var entity = await _context.MaxioClaims.FindAsync(key);
        if (entity != null)
        {
            _context.MaxioClaims.Remove(entity);
            await _context.SaveChangesAsync();
        }
    }

    public sealed class Claim : IAsyncDisposable
    {
        private bool _retain;

        private readonly ClaimStore _store;
        private readonly string _key;

        public Claim(ClaimStore store, string key)
        {
            _store = store;
            _key = key;
        }

        /// <summary>Keep the claim (until it expires) because the write's outcome is unknown.</summary>
        public void Retain() => _retain = true;

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_retain) await _store.HoldAsync(_key);
                else await _store.ReleaseAsync(_key);
            }
            catch
            {
                // the claim expires on its own
            }
        }
    }
}
