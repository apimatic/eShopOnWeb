using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim-before-write: the claim row is inserted (primary key = claim key) BEFORE the Maxio call, so a second
/// concurrent caller is refused by the store and never reaches Maxio. The claim is released when the call settles,
/// and expires after <see cref="StaleAfter"/> if the process died or the outcome stayed unknown.
/// </summary>
public class MaxioClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly IServiceProvider _services;

    public MaxioClaimStore(IServiceProvider services)
    {
        _services = services;
    }

    public async Task<Claim> AcquireAsync(string key, string? payload, CancellationToken ct)
    {
        // each claim uses its own short-lived context so the claim insert never rides on other pending changes
        var scope = (_services.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceScopeFactory)) as Microsoft.Extensions.DependencyInjection.IServiceScopeFactory)!.CreateScope();
        var db = (CatalogContext)scope.ServiceProvider.GetService(typeof(CatalogContext))!;

        var stale = await db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (stale != null && stale.ClaimedAtUtc < DateTime.UtcNow - StaleAfter)
        {
            db.MaxioWriteClaims.Remove(stale);
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { /* someone else removed it */ }
            db.ChangeTracker.Clear();
        }
        else if (stale != null)
        {
            scope.Dispose();
            throw BillingException.Conflict("Another change for this request is already in progress. Try again in a moment.");
        }

        db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, Payload = payload, ClaimedAtUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            scope.Dispose();
            throw BillingException.Conflict("Another change for this request is already in progress. Try again in a moment.");
        }
        return new Claim(scope, db, key);
    }

    public sealed class Claim : IAsyncDisposable
    {
        private readonly Microsoft.Extensions.DependencyInjection.IServiceScope _scope;
        private readonly CatalogContext _db;
        private readonly string _key;

        internal Claim(Microsoft.Extensions.DependencyInjection.IServiceScope scope, CatalogContext db, string key)
        {
            _scope = scope; _db = db; _key = key;
        }

        /// <summary>Set when the Maxio outcome is unknown: the claim stays until it expires.</summary>
        public bool KeepUntilExpiry { get; set; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!KeepUntilExpiry)
                {
                    var row = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == _key);
                    if (row != null)
                    {
                        _db.MaxioWriteClaims.Remove(row);
                        await _db.SaveChangesAsync();
                    }
                }
            }
            catch (Exception)
            {
                // expiry will clear it
            }
            finally
            {
                _scope.Dispose();
            }
        }
    }
}
