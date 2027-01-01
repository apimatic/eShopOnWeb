using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal static class EnrollmentLock
{
    // Bounded stripes for the single-process in-memory provider.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static async Task<IAsyncDisposable> AcquireAsync(AppIdentityDbContext db, string userId, CancellationToken token)
    {
        if (db.Database.IsInMemory())
        {
            var gate = Gates[(byte)StringComparer.Ordinal.GetHashCode(userId)];
            await gate.WaitAsync(token);
            return new Lease(gate);
        }

        try
        {
            return await AcquireSqlLockAsync(db, userId, token);
        }
        catch (System.Data.Common.DbException)
        {
            throw new BillingException(BillingError.Unavailable);
        }
    }

    private static async Task<IAsyncDisposable> AcquireSqlLockAsync(AppIdentityDbContext db, string userId, CancellationToken token)
    {
        // Serialize the lookup/create sequence across API replicas sharing the Identity database.
        // The lock is released by disposing the transaction. No local billing data is written.
        var transaction = await db.Database.BeginTransactionAsync(token);
        try
        {
            var resource = $"eshop:billing:{userId}";
            var result = await db.Database.SqlQuery<int>($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=15000;
                SELECT @result AS [Value];
                """).ToListAsync(token);
            if (result.Single() < 0)
            {
                throw new BillingException(BillingError.Unavailable);
            }

            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
