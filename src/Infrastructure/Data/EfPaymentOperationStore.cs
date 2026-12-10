using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Payment claims in the catalog database. The claim's key is the table's primary key, so the store itself
/// refuses a second claim for the same action (SQL Server: a PK violation surfacing as
/// <see cref="DbUpdateException"/>; EF in-memory: an <see cref="ArgumentException"/> raised by its store
/// under its write lock), even across requests and across app instances sharing the database.
/// </summary>
public sealed class EfPaymentOperationStore : IPaymentOperationStore
{
    private readonly CatalogContext _db;
    private readonly TimeProvider _time;

    public EfPaymentOperationStore(CatalogContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<ClaimResult> ClaimAsync(PaymentOperation candidate, TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        var tracked = _db.PaymentOperations.Local.FindEntry(candidate.Key);
        if (tracked is null)
        {
            var entry = _db.PaymentOperations.Add(candidate);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return new ClaimResult(ClaimOutcome.Acquired, candidate);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                // Refused: someone else holds this claim. Stop tracking our rejected insert so later saves
                // in this request do not try it again.
                entry.State = EntityState.Detached;
            }
        }

        var existing = await LoadFreshAsync(candidate.Key, cancellationToken);
        if (existing is null)
        {
            // Released between our insert and our read: the caller may simply try again.
            return new ClaimResult(ClaimOutcome.InProgress, candidate);
        }

        var now = _time.GetUtcNow();
        switch (existing.State)
        {
            case PaymentOperationState.Succeeded:
                return new ClaimResult(ClaimOutcome.AlreadySucceeded, existing);
            case PaymentOperationState.InProgress when now - existing.UpdatedAt < staleAfter:
                return new ClaimResult(ClaimOutcome.InProgress, existing);
            default:
                // Unknown outcome, or an in-progress claim whose request died: resume it with its stored provider keys.
                existing.MarkResumed(now);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another request resumed it first (UpdatedAt is the concurrency token).
                    _db.Entry(existing).State = EntityState.Detached;
                    return new ClaimResult(ClaimOutcome.InProgress, existing);
                }

                return new ClaimResult(ClaimOutcome.Resumed, existing);
        }
    }

    public async Task SaveAsync(PaymentOperation operation, CancellationToken cancellationToken)
    {
        var entry = _db.Entry(operation);
        if (entry.State == EntityState.Detached)
        {
            _db.PaymentOperations.Update(operation);
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(PaymentOperation operation, CancellationToken cancellationToken)
    {
        var existing = _db.PaymentOperations.Local.FindEntry(operation.Key)?.Entity
            ?? await _db.PaymentOperations.FirstOrDefaultAsync(o => o.Key == operation.Key, cancellationToken);
        if (existing is null)
        {
            return;
        }

        _db.PaymentOperations.Remove(existing);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already released by someone else.
            _db.Entry(existing).State = EntityState.Detached;
        }
    }

    /// <summary>What each provider raises when the claim's primary key already exists (pinned by IntegrationTests).</summary>
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException and not DbUpdateConcurrencyException || ex is ArgumentException;

    private async Task<PaymentOperation?> LoadFreshAsync(string key, CancellationToken cancellationToken)
    {
        var local = _db.PaymentOperations.Local.FindEntry(key);
        if (local is not null)
        {
            await local.ReloadAsync(cancellationToken);
            return local.State == EntityState.Detached ? null : local.Entity;
        }

        return await _db.PaymentOperations.FirstOrDefaultAsync(o => o.Key == key, cancellationToken);
    }
}
