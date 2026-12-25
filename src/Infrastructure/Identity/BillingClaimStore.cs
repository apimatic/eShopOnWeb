using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Register as scoped, with the scoped Identity context.
public class BillingClaimStore
{
    public const int PendingBatchSize = 100;
    private static readonly SemaphoreSlim InMemoryMutationLock = new(1, 1);
    private readonly AppIdentityDbContext _context;

    public BillingClaimStore(AppIdentityDbContext context) => _context = context;

    public async Task<bool> TryCreateAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        if (claim.AttemptId == Guid.Empty) throw new ArgumentException("A nonempty attempt ID is required.", nameof(claim));
        var inMemory = _context.Database.IsInMemory();
        if (inMemory) await InMemoryMutationLock.WaitAsync(cancellationToken);
        try
        {
            try
            {
                _context.BillingClaims.Add(claim);
                await _context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (IsClaimPrimaryKeyViolation(ex, claim))
            {
                return false;
            }
            catch (ArgumentException ex) when (IsInMemoryClaimPrimaryKeyViolation(ex, claim))
            {
                return false;
            }
            finally
            {
                // Do not retry a failed Added entry, or retain successful inserts in
                // the identity map when another attempt uses the same key.
                _context.Entry(claim).State = EntityState.Detached;
            }
        }
        finally
        {
            if (inMemory) InMemoryMutationLock.Release();
        }
    }

    public Task<BillingClaim?> GetAsync(string id, CancellationToken cancellationToken) =>
        _context.BillingClaims.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    // Compatibility overloads cannot distinguish a stale caller from a later
    // attempt. Billing workflows must pass the AttemptId captured with the claim.
    public async Task CompleteAsync(string id, int providerId, CancellationToken cancellationToken)
    {
        var claim = await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException("Claim not found.");
        await CompleteAsync(id, claim.AttemptId, providerId, cancellationToken);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var claim = await GetAsync(id, cancellationToken);
        if (claim is not null) await DeleteAsync(id, claim.AttemptId, cancellationToken);
    }

    public async Task TouchReconciledAsync(string id, CancellationToken cancellationToken)
    {
        var claim = await GetAsync(id, cancellationToken);
        if (claim is not null) await TouchReconciledAsync(id, claim.AttemptId, cancellationToken);
    }

    public async Task CompleteAsync(string id, Guid attemptId, int providerId, CancellationToken cancellationToken)
    {
        if (_context.Database.IsInMemory())
        {
            await InMemoryMutationLock.WaitAsync(cancellationToken);
            try
            {
                var claim = await _context.BillingClaims.SingleOrDefaultAsync(c => c.Id == id && c.AttemptId == attemptId, cancellationToken);
                if (claim is null) throw new InvalidOperationException("Claim attempt not found.");
                try
                {
                    if (claim.State == "Completed" && claim.ProviderId == providerId) return;
                    if (claim.State != "Pending") throw new InvalidOperationException("Claim attempt is not pending.");
                    claim.ProviderId = providerId;
                    claim.State = "Completed";
                    await _context.SaveChangesAsync(cancellationToken);
                }
                finally { _context.Entry(claim).State = EntityState.Detached; }
            }
            finally { InMemoryMutationLock.Release(); }
            return;
        }

        var updated = await _context.BillingClaims
            .Where(c => c.Id == id && c.AttemptId == attemptId && c.State == "Pending")
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.ProviderId, providerId).SetProperty(c => c.State, "Completed"), cancellationToken);
        if (updated == 0 && !await _context.BillingClaims.AsNoTracking().AnyAsync(
            c => c.Id == id && c.AttemptId == attemptId && c.State == "Completed" && c.ProviderId == providerId, cancellationToken))
            throw new InvalidOperationException("Claim attempt is no longer pending.");
    }

    public async Task DeleteAsync(string id, Guid attemptId, CancellationToken cancellationToken)
    {
        if (_context.Database.IsInMemory())
        {
            await InMemoryMutationLock.WaitAsync(cancellationToken);
            try
            {
                var claim = await _context.BillingClaims.SingleOrDefaultAsync(c => c.Id == id && c.AttemptId == attemptId && c.State == "Pending", cancellationToken);
                if (claim is null) return;
                try
                {
                    _context.BillingClaims.Remove(claim);
                    await _context.SaveChangesAsync(cancellationToken);
                }
                finally { _context.Entry(claim).State = EntityState.Detached; }
            }
            finally { InMemoryMutationLock.Release(); }
            return;
        }

        await _context.BillingClaims.Where(c => c.Id == id && c.AttemptId == attemptId && c.State == "Pending")
            .ExecuteDeleteAsync(cancellationToken);
    }

    // Record a read attempt, never a permission to repeat a provider write.
    public async Task TouchReconciledAsync(string id, Guid attemptId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (_context.Database.IsInMemory())
        {
            await InMemoryMutationLock.WaitAsync(cancellationToken);
            try
            {
                var claim = await _context.BillingClaims.SingleOrDefaultAsync(c => c.Id == id && c.AttemptId == attemptId && c.State == "Pending", cancellationToken);
                if (claim is null) return;
                try
                {
                    claim.LastReconciledAt = now;
                    await _context.SaveChangesAsync(cancellationToken);
                }
                finally { _context.Entry(claim).State = EntityState.Detached; }
            }
            finally { InMemoryMutationLock.Release(); }
            return;
        }

        await _context.BillingClaims.Where(c => c.Id == id && c.AttemptId == attemptId && c.State == "Pending")
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.LastReconciledAt, now), cancellationToken);
    }

    public Task<List<BillingClaim>> PendingAsync(CancellationToken cancellationToken) =>
        _context.BillingClaims.AsNoTracking()
            .Where(c => c.State == "Pending")
            .OrderBy(c => c.LastReconciledAt).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Take(PendingBatchSize)
            .ToListAsync(cancellationToken);

    private static bool IsClaimPrimaryKeyViolation(DbUpdateException exception, BillingClaim claim) =>
        exception.Entries.Count == 1 && ReferenceEquals(exception.Entries[0].Entity, claim) &&
        exception.InnerException is SqlException sql &&
        sql.Errors.Cast<SqlError>().Any(error =>
            (error.Number == 2627 || error.Number == 2601) &&
            error.Message.Contains("PK_BillingClaims", StringComparison.Ordinal));

    private bool IsInMemoryClaimPrimaryKeyViolation(ArgumentException exception, BillingClaim claim) =>
        _context.Database.IsInMemory() &&
        // InMemoryTable.Create calls Dictionary.Add; limit this to its duplicate-key
        // exception and to a save containing only this claim, not unrelated changes.
        exception.TargetSite?.Name == "ThrowAddingDuplicateWithKeyArgumentException" &&
        exception.TargetSite.DeclaringType?.FullName == "System.ThrowHelper" &&
        exception.StackTrace?.Contains("Microsoft.EntityFrameworkCore.InMemory.Storage.Internal.InMemoryTable", StringComparison.Ordinal) == true &&
        _context.ChangeTracker.Entries().Count(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted) == 1 &&
        _context.Entry(claim).State == EntityState.Added;
}
