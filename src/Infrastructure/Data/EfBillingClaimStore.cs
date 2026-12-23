using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// <see cref="IBillingClaimStore"/> on the application's own database. Each operation runs in its own
/// short-lived <see cref="CatalogContext"/>: a refused insert must not leave an entity behind in the
/// request's context (it would fail every later save), and a claim write must not flush unrelated changes.
/// </summary>
public class EfBillingClaimStore : IBillingClaimStore
{
    // SQL Server: 2627 = primary key / unique constraint violation, 2601 = duplicate row in a unique index.
    private const int SqlServerPrimaryKeyViolation = 2627;
    private const int SqlServerDuplicateKeyRow = 2601;

    private readonly DbContextOptions<CatalogContext> _options;

    public EfBillingClaimStore(DbContextOptions<CatalogContext> options)
    {
        _options = options;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(db, ex))
        {
            // The store refused the second claim for this key. That refusal is the duplicate guard.
            return false;
        }
    }

    public async Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        return await db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public async Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        var stampAsRead = claim.ConcurrencyStamp;
        claim.RenewConcurrencyStamp();

        var entry = db.Attach(claim);
        entry.State = EntityState.Modified;
        entry.Property(c => c.ConcurrencyStamp).OriginalValue = stampAsRead;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task<bool> TryDeleteAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        await using var db = new CatalogContext(_options);
        db.Attach(claim).State = EntityState.Deleted;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private static bool IsDuplicateKey(CatalogContext db, Exception ex)
    {
        if (db.Database.IsInMemory())
        {
            // The in-memory provider reports a duplicate primary key as an ArgumentException from its key
            // table rather than a DbUpdateException (pinned by EfBillingClaimStoreTests).
            return ex is ArgumentException or DbUpdateException { InnerException: ArgumentException };
        }

        return IsSqlServerDuplicateKey(ex);
    }

    // Kept in its own method, never inlined, so SqlClient is only loaded when a relational provider is
    // actually in use. Loading it in an in-memory process is not harmless: the endpoint discovery in
    // PublicApi scans every loaded assembly and cannot enumerate SqlClient's types.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsSqlServerDuplicateKey(Exception ex) =>
        ex is DbUpdateException { InnerException: SqlException sql } &&
        sql.Number is SqlServerPrimaryKeyViolation or SqlServerDuplicateKeyRow;
}
