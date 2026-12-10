using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Claims stored in the catalog database's PaymentClaims table, keyed by the claim key. The insert of a second claim
/// with the same key is refused by the primary key (both SQL Server and the in-memory provider enforce it). Each call
/// uses its own short-lived context so a refused insert never leaks into the caller's unit of work.
/// </summary>
public class PaymentClaimStore : IPaymentClaimStore
{
    private readonly DbContextOptions<CatalogContext> _options;
    private readonly TimeProvider _time;

    public PaymentClaimStore(DbContextOptions<CatalogContext> options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    public async Task<bool> TryClaimAsync(string key, TimeSpan? lease, CancellationToken cancellationToken)
    {
        if (await TryInsertAsync(key, lease, cancellationToken))
        {
            return true;
        }

        // Held. A lease whose holder crashed may be taken over once it has expired.
        await using (var db = new CatalogContext(_options))
        {
            var existing = await db.PaymentClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
            if (existing is null)
            {
                return await TryInsertAsync(key, lease, cancellationToken); // released in the meantime
            }
            if (!existing.IsExpired(_time.GetUtcNow()))
            {
                return false;
            }
        }

        await ReleaseAsync(key, cancellationToken);
        // Two callers may both see the expired claim; the primary key still lets only one of them re-insert it.
        return await TryInsertAsync(key, lease, cancellationToken);
    }

    public async Task ReleaseAsync(string key, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        var existing = await db.PaymentClaims.FirstOrDefaultAsync(c => c.Key == key, cancellationToken);
        if (existing is null) return;
        db.PaymentClaims.Remove(existing);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already released by someone else.
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        return await db.PaymentClaims.AsNoTracking().AnyAsync(c => c.Key == key, cancellationToken);
    }

    private async Task<bool> TryInsertAsync(string key, TimeSpan? lease, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        db.PaymentClaims.Add(new PaymentClaim(key, _time.GetUtcNow(), lease));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Relational providers: a primary-key violation means the claim is already held. Any other failure
            // (connection, schema) leaves no row behind and is rethrown rather than mistaken for a held claim.
            if (await ExistsAsync(key, cancellationToken)) return false;
            throw;
        }
        catch (ArgumentException) when (db.Database.IsInMemory())
        {
            // In-memory provider: "An item with the same key has already been added" — the claim is already held.
            return false;
        }
    }
}
