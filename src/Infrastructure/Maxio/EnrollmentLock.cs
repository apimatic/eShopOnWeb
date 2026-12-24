using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Serialize the read-before-create sequence across hosts sharing the Identity database.
// No billing data is stored here. Disposing the transaction releases the application lock.
public sealed class EnrollmentLock(AppIdentityDbContext identity)
{
    // The in-memory Identity store is process-local. Bound memory instead of keeping a lock per shopper forever.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<T> RunAsync<T>(string reference, Func<Task<T>> enroll, CancellationToken token)
    {
        if (identity.Database.IsSqlServer())
        {
            await using var transaction = await identity.Database.BeginTransactionAsync(token);
            var acquired = await identity.Database.SqlQuery<int>($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {reference}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 15000;
                SELECT @result AS Value;
                """).ToListAsync(token);
            if (acquired.Single() < 0) throw new BillingException(BillingFailure.Unavailable);
            return await enroll();
        }

        var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
        await gate.WaitAsync(token);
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
