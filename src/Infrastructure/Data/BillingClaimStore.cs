using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// <see cref="IBillingClaimStore"/> over <see cref="CatalogContext"/>. The refusal of a duplicate claim is the
/// store's own primary-key check, not a read-before-write; the refusal of a racing takeover is EF Core's
/// optimistic-concurrency check on <see cref="BillingClaim.Version"/>. Every operation leaves the context's change
/// tracker without the claim, so the scoped context stays usable after a refusal.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryAddAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : BillingClaim
    {
        var entry = _db.Set<TClaim>().Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Relational providers (SQL Server): primary-key violation — the store refused the second claim.
            return false;
        }
        catch (ArgumentException) when (_db.Database.IsInMemory())
        {
            // The EF Core in-memory provider refuses a duplicate key on insert with ArgumentException
            // ("An item with the same key has already been added"), atomically under its store lock.
            // Proven by BillingClaimStoreTests.
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public Task<TClaim?> FindAsync<TClaim>(string key, CancellationToken cancellationToken) where TClaim : BillingClaim =>
        _db.Set<TClaim>().AsNoTracking().FirstOrDefaultAsync(c => EF.Property<string>(c, KeyName<TClaim>()) == key, cancellationToken);

    public async Task<bool> TryUpdateAsync<TClaim>(TClaim claim, Action<TClaim> mutate, CancellationToken cancellationToken) where TClaim : BillingClaim
    {
        // Attach as read: the current Version becomes the original value the UPDATE is conditioned on.
        var entry = _db.Set<TClaim>().Attach(claim);
        try
        {
            mutate(claim);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    public async Task<bool> TryRemoveAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : BillingClaim
    {
        var entry = _db.Set<TClaim>().Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    private string KeyName<TClaim>() where TClaim : BillingClaim =>
        _db.Model.FindEntityType(typeof(TClaim))!.FindPrimaryKey()!.Properties[0].Name;
}
