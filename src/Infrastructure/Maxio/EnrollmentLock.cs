using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Maxio guarantees unique customer references. The spec doesn't promise atomic
// subscription creation by reference, so serialize the read/create sequence per shopper.
public sealed class EnrollmentLock(AppIdentityDbContext identity)
{
    // Bounded storage for the single-process in-memory demo.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<Enrollment> RunAsync(string userId, Func<Task<Enrollment>> enroll, CancellationToken ct)
    {
        if (!identity.Database.IsSqlServer())
        {
            var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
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

        // Share a transaction-scoped application lock across API replicas. No user
        // rows are locked, and disposing the transaction always releases the lock.
        try
        {
            await using var transaction = await identity.Database.BeginTransactionAsync(ct);
            var resource = "eshop:subscribe:" + userId;
            await identity.Database.ExecuteSqlInterpolatedAsync($@"
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 20000;
                IF @result < 0 THROW 51000, 'Enrollment lock unavailable', 1;", ct);
            var result = await enroll();
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (DbException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
    }
}
