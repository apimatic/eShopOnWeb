using System.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> SDK call -> release. The claim is a row whose primary key is the operation key, so the store
/// refuses a second concurrent claim before it reaches Maxio.
/// </summary>
public class BillingClaims
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly CatalogContext _db;

    public BillingClaims(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>Takes the claim; throws a 409 <see cref="BillingException"/> when another caller holds it.</summary>
    public async Task<ClaimHandle> AcquireAsync(string key, string conflictMessage, CancellationToken ct)
    {
        if (key.Length > 256) key = key[..256];
        var token = Guid.NewGuid().ToString("N");

        // A claim left by a crashed process expires.
        var cutoff = DateTimeOffset.UtcNow - StaleAfter;
        var stale = await _db.BillingClaims.Where(c => c.ClaimKey == key).ToListAsync(ct);
        foreach (var s in stale.Where(c => c.CreatedAt < cutoff))
        {
            _db.BillingClaims.Remove(s);
            try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
        }

        _db.BillingClaims.Add(new BillingClaim { ClaimKey = key, Token = token, CreatedAt = DateTimeOffset.UtcNow });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage, ex);
        }
        return new ClaimHandle(this, key, token, token);
    }

    internal async Task ReleaseAsync(string key, string token)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.BillingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key && c.Token == token);
            if (row != null)
            {
                _db.BillingClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception)
        {
            // the claim expires on its own
        }
    }

    public sealed class ClaimHandle : IAsyncDisposable
    {
        private readonly BillingClaims _owner;
        private readonly string _key;
        private readonly string _claimToken;

        internal ClaimHandle(BillingClaims owner, string key, string claimToken, string token)
        {
            _owner = owner;
            _key = key;
            _claimToken = claimToken;
            Token = token;
        }

        /// <summary>Per-attempt token, usable as a Maxio reference / uniqueness token.</summary>
        public string Token { get; }

        public ValueTask DisposeAsync() => new(_owner.ReleaseAsync(_key, _claimToken));
    }
}
