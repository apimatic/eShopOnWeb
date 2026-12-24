using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Serialize the read-before-create sequence, including across API instances sharing Identity.
// No billing data is stored locally. The SQL transaction owns only the application lock.
public sealed class EnrollmentLock(AppIdentityDbContext identity)
{
    // The in-memory provider is process-local. Bound the lock count instead of retaining user IDs.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<T> RunAsync<T>(string userId, Func<Task<T>> enroll, CancellationToken ct)
    {
        var db = identity.Database;
        if (db.IsSqlServer())
        {
            var resource = "subscription:" + userId;
            await using var transaction = await db.BeginTransactionAsync(ct);
            var result = await db.SqlQuery<int>($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=15000;
                SELECT @result AS [Value];
                """).ToListAsync(ct);
            if (result.Single() < 0) throw new BillingException(BillingFailure.Unavailable);
            return await enroll();
        }

        var gate = Gates[(uint)userId.GetHashCode(StringComparison.Ordinal) % Gates.Length];
        await gate.WaitAsync(ct);
        try
        {
            return await enroll();
        }
        finally
        {
            gate.Release();
        }
    }
}
