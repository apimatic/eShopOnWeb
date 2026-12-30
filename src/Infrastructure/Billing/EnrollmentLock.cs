using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Maxio guarantees unique customer references. Do not assume the same guarantee
// for subscription references. Serialize the read and write for each shopper.
internal static class EnrollmentLock
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static async Task<IAsyncDisposable> AcquireAsync(AppIdentityDbContext db, string userId, CancellationToken ct)
    {
        if (db.Database.IsInMemory())
        {
            // A bounded set of gates for the single-process demo.
            var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
            await gate.WaitAsync(ct);
            return new Lease(gate);
        }

        // Replicas share the Identity database. The transaction owns only an
        // application lock (no row locks or writes). Disposal releases it.
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var resource = "eshop:enrollment:" + userId;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DECLARE @result int;
                    EXEC @result = sys.sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 15000;
                    IF @result < 0 THROW 51000, 'Enrollment lock unavailable', 1;
                    """, ct);
                return transaction;
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch (DbException)
        {
            throw new BillingException(BillingFailure.Unavailable);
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
