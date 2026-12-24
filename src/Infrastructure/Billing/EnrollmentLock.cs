using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Serialize the remote read/check/create sequence for one shopper, including
// across API instances sharing the Identity database. No billing data is stored here.
internal static class EnrollmentLock
{
    private static readonly SemaphoreSlim[] LocalLocks = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static async Task<T> RunAsync<T>(AppIdentityDbContext context, string reference,
        Func<Task<T>> enroll, CancellationToken ct)
    {
        if (context.Database.IsInMemory())
        {
            // Fixed stripes bound memory even if many different shoppers subscribe.
            var gate = LocalLocks[(uint)reference.GetHashCode() % LocalLocks.Length];
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(15), ct))
                throw new BillingException(BillingFailure.Unavailable);
            try { return await enroll(); }
            finally { gate.Release(); }
        }

        // A transaction-owned SQL Server application lock is released on disposal,
        // including on timeout or cancellation. There are no database writes to commit.
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        var result = await context.Database.SqlQuery<int>($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={reference}, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=15000;
            SELECT @result AS [Value];
            """).ToListAsync(ct);
        if (result.Single() < 0) throw new BillingException(BillingFailure.Unavailable);
        return await enroll();
    }
}
