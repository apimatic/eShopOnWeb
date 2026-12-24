using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Serialize the lookup/create sequence per shopper, including across PublicApi instances
// sharing SQL Server. The in-memory store is process-local; bound its lock footprint.
public sealed class EnrollmentLock(AppIdentityDbContext identity)
{
    private static readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<Enrollment> RunAsync(string userId, Func<Task<Enrollment>> enroll, CancellationToken token)
    {
        if (identity.Database.IsSqlServer())
        {
            // Transaction ownership releases the advisory lock on disposal, even on error.
            await using var transaction = await identity.Database.BeginTransactionAsync(token);
            var resource = $"eshop:subscribe:{userId}";
            var results = await identity.Database.SqlQuery<int>($"""
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = {resource}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 15000;
                SELECT @result AS Value;
                """).ToListAsync(token);
            if (results.Single() < 0) throw new BillingException(BillingFailure.Unavailable);
            return await enroll();
        }

        var gate = _gates[(uint)userId.GetHashCode(StringComparison.Ordinal) % _gates.Length];
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(15), token))
            throw new BillingException(BillingFailure.Unavailable);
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
