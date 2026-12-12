using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Insert-or-fail claims and optimistic updates on the application's own store (<see cref="CatalogContext"/>).
/// The store refusing a second primary-key insert is what stops a double-click reaching Maxio twice.
/// </summary>
internal sealed class ClaimStore
{
    private readonly CatalogContext _db;

    public ClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public CatalogContext Db => _db;

    /// <summary>Inserts <paramref name="claim"/>; returns false when a row with the same key already exists.</summary>
    public async Task<bool> TryInsertAsync<T>(T claim, CancellationToken cancellationToken) where T : class
    {
        _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
        catch
        {
            _db.Entry(claim).State = EntityState.Detached;
            throw;
        }
    }

    /// <summary>
    /// Saves pending changes to <paramref name="entity"/>; returns false when another request changed or
    /// removed it first (its concurrency token no longer matches).
    /// </summary>
    public async Task<bool> TrySaveAsync<T>(T entity, CancellationToken cancellationToken) where T : class
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>Releases a claim, unless another request has already taken it over.</summary>
    public async Task<bool> TryReleaseAsync<T>(T claim, CancellationToken cancellationToken) where T : class
    {
        _db.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private bool IsDuplicateKey(Exception ex) => ex switch
    {
        // SQL Server: primary-key (2627) or unique-index (2601) violation.
        DbUpdateException { InnerException: SqlException { Number: 2627 or 2601 } } => true,
        // EF in-memory provider (UseOnlyInMemoryDatabase=true): the store's key dictionary refuses the add.
        ArgumentException when _db.Database.IsInMemory() => true,
        _ => false,
    };
}
