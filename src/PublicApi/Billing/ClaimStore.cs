using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims one in-flight write before the SDK call. The store's primary key refuses a second claim.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db) => _db = db;

    public async Task<Claim> ClaimAsync(string key, CancellationToken ct)
    {
        key = key.Length > 450 ? key[..450] : key;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var entity = new MaxioWriteClaim { Key = key, CreatedAtUtc = DateTime.UtcNow };
            _db.MaxioWriteClaims.Add(entity);
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(_db, entity);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
            {
                // the store refused: DbUpdateException on a relational store, ArgumentException on the in-memory one
                _db.Entry(entity).State = EntityState.Detached;
                // A claim whose owner died is expired so it cannot refuse callers forever.
                var existing = await _db.MaxioWriteClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (existing is not null && DateTime.UtcNow - existing.CreatedAtUtc > Ttl)
                {
                    _db.MaxioWriteClaims.Remove(new MaxioWriteClaim { Key = key });
                    try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
                    continue;
                }
                throw BillingException.Conflict("Another request for the same operation is already in progress.");
            }
        }
        throw BillingException.Conflict("Another request for the same operation is already in progress.");
    }

    public sealed class Claim : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly MaxioWriteClaim _entity;
        internal Claim(CatalogContext db, MaxioWriteClaim entity) { _db = db; _entity = entity; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _db.MaxioWriteClaims.Remove(_entity);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // an expired claim is swept by the TTL
            }
        }
    }
}
