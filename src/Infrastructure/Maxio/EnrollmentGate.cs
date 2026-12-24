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

// Maxio documents customer reference uniqueness, but not atomic subscription
// deduplication. Serialize the read/create pair, even across API replicas.
public sealed class EnrollmentGate(AppIdentityDbContext identity)
{
    private static readonly SemaphoreSlim[] LocalGates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<Enrollment> RunAsync(string userId, Func<Task<Enrollment>> enroll, CancellationToken ct)
    {
        if (identity.Database.IsInMemory())
        {
            // In-memory identity stores are process-local. Bound the number of
            // gates instead of retaining a semaphore per user indefinitely.
            var gate = LocalGates[(uint)userId.GetHashCode() % LocalGates.Length];
            await gate.WaitAsync(ct);
            try { return await enroll(); }
            finally { gate.Release(); }
        }

        try
        {
            // The existing SQL Server identity database is shared by replicas.
            // No tables are locked or written; disposal releases the application
            // lock on every exit, including cancellation and connection failure.
            await using var transaction = await identity.Database.BeginTransactionAsync(ct);
            var resource = $"eshop:enroll:{userId}";
            await identity.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource = {resource},
                    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
                IF @result < 0 THROW 50001, 'Enrollment lock unavailable', 1;
                """, ct);
            return await enroll();
        }
        catch (DbException ex)
        {
            throw new BillingException(BillingFailure.Unavailable, ex);
        }
    }
}
