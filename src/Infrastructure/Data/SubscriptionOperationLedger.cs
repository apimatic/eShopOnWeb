using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class SubscriptionOperationLedger : ISubscriptionOperationLedger
{
    // EF InMemory does not enforce unique indexes. Serialize all ledger writes within
    // this process, including across independently constructed service instances.
    private static readonly SemaphoreSlim InMemoryGate = new(1, 1);
    private readonly CatalogContext _context;

    public SubscriptionOperationLedger(CatalogContext context) => _context = context;

    public async Task<SubscriptionOperationClaim> ClaimAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken = default)
    {
        ValidateKey(site, identityUserId, productHandle);
        EnsureSupportedProvider();
        // A successful claim must be committed before the caller can issue a remote request.
        if (_context.Database.IsSqlServer() && (_context.Database.CurrentTransaction != null || _context.Database.GetEnlistedTransaction() != null || System.Transactions.Transaction.Current != null))
            throw new InvalidOperationException("A subscription claim cannot run inside an existing transaction.");
        if (_context.Database.IsInMemory())
        {
            await InMemoryGate.WaitAsync(cancellationToken);
            try
            {
                var existing = await FindAsync(site, identityUserId, productHandle, cancellationToken);
                if (existing != null) return new(false, existing);
                return await InsertAsync(site, identityUserId, productHandle, cancellationToken);
            }
            finally { InMemoryGate.Release(); }
        }

        return await ClaimSqlAsync(site, identityUserId, productHandle, cancellationToken);
    }

    // Keep the SqlClient type reference out of the InMemory claim path. Loading
    // SqlClient there can break assembly scanners in hosts that only use InMemory.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<SubscriptionOperationClaim> ClaimSqlAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken)
    {
        // The unique index is the cross-process arbiter. Never call the remote
        // service until this insert has successfully committed.
        try
        {
            return await InsertAsync(site, identityUserId, productHandle, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
        {
            var existing = await FindAsync(site, identityUserId, productHandle, cancellationToken);
            if (existing == null) throw;
            return new(false, existing);
        }
    }

    public Task<SubscriptionOperation?> GetAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken = default)
    {
        ValidateKey(site, identityUserId, productHandle);
        EnsureSupportedProvider();
        return FindAsync(site, identityUserId, productHandle, cancellationToken);
    }

    public async Task CompleteAsync(Guid operationId, string remoteSubscriptionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(remoteSubscriptionId)) throw new ArgumentException("A remote subscription ID is required.", nameof(remoteSubscriptionId));
        EnsureSupportedProvider();
        if (_context.Database.IsInMemory())
        {
            await InMemoryGate.WaitAsync(cancellationToken);
            try
            {
                var operation = await _context.SubscriptionOperations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == operationId, cancellationToken);
                if (operation == null) throw new InvalidOperationException("Subscription operation not found.");
                if (operation.Status == SubscriptionOperationStatus.Completed)
                {
                    if (operation.RemoteSubscriptionId != remoteSubscriptionId) throw new InvalidOperationException("Subscription operation is already completed with a different remote ID.");
                    return;
                }
                operation.Status = SubscriptionOperationStatus.Completed;
                operation.RemoteSubscriptionId = remoteSubscriptionId;
                await UpdateInMemoryAsync(operation, cancellationToken);
            }
            finally { InMemoryGate.Release(); }
            return;
        }

        var updated = await _context.SubscriptionOperations
            .Where(x => x.Id == operationId && x.Status != SubscriptionOperationStatus.Completed)
            .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, SubscriptionOperationStatus.Completed)
                                      .SetProperty(o => o.RemoteSubscriptionId, remoteSubscriptionId), cancellationToken);
        if (updated == 0)
        {
            var existing = await _context.SubscriptionOperations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == operationId, cancellationToken);
            if (existing == null) throw new InvalidOperationException("Subscription operation not found.");
            if (existing.Status != SubscriptionOperationStatus.Completed || existing.RemoteSubscriptionId != remoteSubscriptionId)
                throw new InvalidOperationException("Subscription operation is already completed with a different remote ID.");
        }
    }

    public async Task MarkOutcomeUnknownAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        EnsureSupportedProvider();
        if (_context.Database.IsInMemory())
        {
            await InMemoryGate.WaitAsync(cancellationToken);
            try
            {
                var operation = await _context.SubscriptionOperations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == operationId, cancellationToken);
                if (operation == null) throw new InvalidOperationException("Subscription operation not found.");
                if (operation.Status == SubscriptionOperationStatus.Pending)
                {
                    operation.Status = SubscriptionOperationStatus.OutcomeUnknown;
                    await UpdateInMemoryAsync(operation, cancellationToken);
                }
            }
            finally { InMemoryGate.Release(); }
            return;
        }

        var updated = await _context.SubscriptionOperations
            .Where(x => x.Id == operationId && x.Status == SubscriptionOperationStatus.Pending)
            .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, SubscriptionOperationStatus.OutcomeUnknown), cancellationToken);
        if (updated == 0 && !await _context.SubscriptionOperations.AsNoTracking().AnyAsync(x => x.Id == operationId, cancellationToken))
            throw new InvalidOperationException("Subscription operation not found.");
    }

    private async Task<SubscriptionOperationClaim> InsertAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken)
    {
        var operation = new SubscriptionOperation { Id = Guid.NewGuid(), Site = site, IdentityUserId = identityUserId, ProductHandle = productHandle, Status = SubscriptionOperationStatus.Pending };
        _context.SubscriptionOperations.Add(operation);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return new(true, operation);
        }
        finally { _context.Entry(operation).State = EntityState.Detached; }
    }

    private async Task UpdateInMemoryAsync(SubscriptionOperation operation, CancellationToken cancellationToken)
    {
        _context.SubscriptionOperations.Update(operation);
        try { await _context.SaveChangesAsync(cancellationToken); }
        finally { _context.Entry(operation).State = EntityState.Detached; }
    }

    private Task<SubscriptionOperation?> FindAsync(string site, string identityUserId, string productHandle, CancellationToken cancellationToken) =>
        _context.SubscriptionOperations.AsNoTracking().SingleOrDefaultAsync(x => x.Site == site && x.IdentityUserId == identityUserId && x.ProductHandle == productHandle, cancellationToken);

    private void EnsureSupportedProvider()
    {
        if (!_context.Database.IsSqlServer() && !_context.Database.IsInMemory())
            throw new NotSupportedException("Subscription ledger requires SQL Server or EF InMemory.");
    }

    private static void ValidateKey(string site, string identityUserId, string productHandle)
    {
        ValidatePart(site, 128, nameof(site));
        ValidatePart(identityUserId, 450, nameof(identityUserId));
        ValidatePart(productHandle, 128, nameof(productHandle));
    }

    private static void ValidatePart(string value, int maxLength, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
            throw new ArgumentException($"Value must be non-empty and no more than {maxLength} characters.", name);
    }
}
