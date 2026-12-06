using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims a billing write before it reaches Maxio. The primary key (Kind, Key) of <see cref="MaxioClaim"/>
/// makes the store refuse a second claim; a claim is released when the write settles and expires if never released.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Expiry = TimeSpan.FromMinutes(3);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    public async Task<IAsyncDisposable> ClaimAsync(string kind, string key, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - Expiry;
        var stale = await _db.MaxioClaims.Where(c => c.Kind == kind && c.Key == key).ToListAsync(ct);
        foreach (var s in stale.Where(s => s.CreatedAt < cutoff))
        {
            _db.MaxioClaims.Remove(s);
        }
        if (_db.ChangeTracker.HasChanges())
        {
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.MaxioClaims.Add(new MaxioClaim { Kind = kind, Key = key, CreatedAt = DateTimeOffset.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new DuplicateException("The same request is already being processed. Try again shortly.");
        }
        return new Claim(_db, kind, key);
    }

    private sealed class Claim : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _kind;
        private readonly string _key;

        public Claim(CatalogContext db, string kind, string key) { _db = db; _kind = kind; _key = key; }

        public async ValueTask DisposeAsync()
        {
            _db.ChangeTracker.Clear();
            var mine = await _db.MaxioClaims.FindAsync(_kind, _key);
            if (mine != null)
            {
                _db.MaxioClaims.Remove(mine);
                await _db.SaveChangesAsync();
            }
        }
    }
}
