using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class SubscriptionIdempotencyStore : ISubscriptionIdempotencyStore
{
    // EF InMemory does not translate a duplicate primary key into a database exception. Serialize
    // its check and insert across store instances; SQL Server instead relies on its primary key.
    private static readonly SemaphoreSlim InMemoryStartLock = new(1, 1);
    private readonly DbContextOptions<CatalogContext> _options;

    public SubscriptionIdempotencyStore(DbContextOptions<CatalogContext> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<bool> TryStartAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        await using var context = new CatalogContext(_options);
        if (context.Database.IsInMemory())
        {
            await InMemoryStartLock.WaitAsync(cancellationToken);
            try
            {
                if (await context.SubscriptionIdempotencyOperations.AnyAsync(operation => operation.Key == key, cancellationToken))
                {
                    return false;
                }

                context.SubscriptionIdempotencyOperations.Add(new SubscriptionIdempotencyOperation(key));
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            finally
            {
                InMemoryStartLock.Release();
            }
        }

        if (!context.Database.IsSqlServer())
        {
            throw new NotSupportedException("Only SQL Server and EF InMemory are supported.");
        }

        var operation = new SubscriptionIdempotencyOperation(key);
        context.SubscriptionIdempotencyOperations.Add(operation);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (IsDuplicateKey(exception, operation))
        {
            return false;
        }
    }

    public async Task<SubscriptionIdempotencyResult?> GetAsync(string key, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        await using var context = new CatalogContext(_options);
        var operation = await context.SubscriptionIdempotencyOperations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Key == key, cancellationToken);
        return operation is null ? null : new SubscriptionIdempotencyResult(operation.Key, operation.Status, operation.RemoteId);
    }

    public async Task<bool> CompleteAsync(string key, long remoteId, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        await using var context = new CatalogContext(_options);
        var operation = await context.SubscriptionIdempotencyOperations
            .SingleOrDefaultAsync(item => item.Key == key, cancellationToken);
        if (operation is null || operation.Status != SubscriptionIdempotencyStatus.Started)
        {
            return false;
        }

        operation.Status = SubscriptionIdempotencyStatus.Completed;
        operation.RemoteId = remoteId;
        try
        {
            // Status is a concurrency token, so the update succeeds only while still Started.
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private static bool IsDuplicateKey(DbUpdateException exception, SubscriptionIdempotencyOperation operation)
    {
        return exception.Entries.Count == 1 && ReferenceEquals(exception.Entries[0].Entity, operation)
            && exception.InnerException is SqlException sqlException
            && (sqlException.Number == 2601 || sqlException.Number == 2627)
            && sqlException.Message.Contains("PK_SubscriptionIdempotencyOperations", StringComparison.Ordinal);
    }

    private static void ValidateKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200 || key.EndsWith(' '))
        {
            throw new ArgumentException("The key must be nonblank, at most 200 characters, and not end in a space.", nameof(key));
        }
    }
}
