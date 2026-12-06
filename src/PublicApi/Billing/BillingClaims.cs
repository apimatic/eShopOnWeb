using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims a billing write in the app's own database before Maxio is called. The primary key on
/// <see cref="BillingClaim.ClaimKey"/> is what refuses a second caller.
/// </summary>
public class BillingClaims
{
    /// <summary>Longer than a whole billing call (45 s) plus settlement; an older claim is abandoned and taken over.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    private readonly CatalogContext _db;

    public BillingClaims(CatalogContext db) => _db = db;

    public async Task<Claim> ClaimAsync(string key, string? detail, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _db.BillingClaims.Add(new BillingClaim { ClaimKey = key, ClaimedAtUtc = DateTime.UtcNow, Detail = detail });
            try
            {
                await _db.SaveChangesAsync(ct);
                return new Claim(this, key);
            }
            catch (Exception e) when (e is DbUpdateException or InvalidOperationException)
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
                if (existing is not null && existing.ClaimedAtUtc < DateTime.UtcNow - StaleAfter)
                {
                    await ReleaseAsync(key);
                    continue;
                }
                throw new BillingException(409, "The same request is already being processed.");
            }
        }
        throw new BillingException(409, "The same request is already being processed.");
    }

    internal async Task ReleaseAsync(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            _db.BillingClaims.Remove(new BillingClaim { ClaimKey = key });
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // already gone (taken over after going stale)
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    public sealed class Claim : IAsyncDisposable
    {
        private readonly BillingClaims _owner;
        private readonly string _key;
        public Claim(BillingClaims owner, string key) { _owner = owner; _key = key; }
        public ValueTask DisposeAsync() => new(_owner.ReleaseAsync(_key));
    }
}
