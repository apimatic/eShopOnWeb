using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Serialize the check/create sequence per account, including concurrent signups
// for different products. Maxio remains the only store for subscriptions.
public sealed class EnrollmentLock(AppIdentityDbContext identity)
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<T> RunAsync<T>(string reference, Func<Task<T>> enroll, CancellationToken ct)
    {
        if (identity.Database.IsInMemory())
        {
            // A bounded set of process-local locks for the single-host demo.
            var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
            await gate.WaitAsync(ct);
            try { return await enroll(); }
            finally { gate.Release(); }
        }

        // SQL Server coordinates all PublicApi replicas sharing the Identity DB.
        // Transaction disposal releases the application lock even on failure.
        await using var transaction = await identity.Database.BeginTransactionAsync(ct);
        var results = await identity.Database.SqlQuery<int>($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={reference}, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=15000;
            SELECT @result AS Value;
            """).ToListAsync(ct);
        if (results.Single() < 0) throw new BillingException(BillingFailure.Unavailable);
        return await enroll();
    }
}
