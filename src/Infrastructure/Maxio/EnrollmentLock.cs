using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Serialize lookup + creation across PublicApi instances sharing the Identity database.
// No local billing records are written. Disposing the transaction releases the SQL lock.
internal static class EnrollmentLock
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static async Task<IAsyncDisposable> AcquireAsync(AppIdentityDbContext db, string userId,
        CancellationToken token)
    {
        if (db.Database.IsInMemory())
        {
            var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
            await gate.WaitAsync(token);
            return new Lease(gate);
        }

        try
        {
            return await AcquireSqlLockAsync(db, userId, token);
        }
        catch (DbException)
        {
            throw new MaxioException(BillingFailure.Unavailable);
        }
    }

    private static async Task<IAsyncDisposable> AcquireSqlLockAsync(AppIdentityDbContext db, string userId,
        CancellationToken token)
    {
        var transaction = await db.Database.BeginTransactionAsync(token);
        try
        {
            var resource = $"billing-enrollment:{userId}";
            await db.Database.ExecuteSqlInterpolatedAsync($@"
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 15000;
                IF @result < 0 THROW 50001, 'Could not lock enrollment.', 1;", token);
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
