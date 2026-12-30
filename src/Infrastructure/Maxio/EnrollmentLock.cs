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

public sealed class EnrollmentLock
{
    // Bounded memory for the single-process in-memory store.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly AppIdentityDbContext _identity;

    public EnrollmentLock(AppIdentityDbContext identity)
    {
        _identity = identity;
    }

    internal async Task<Enrollment> RunAsync(string reference, Func<Task<Enrollment>> action, CancellationToken ct)
    {
        if (_identity.Database.IsSqlServer())
        {
            try
            {
                // Coordinate replicas using the existing Identity database. No billing data is stored here.
                await using var transaction = await _identity.Database.BeginTransactionAsync(ct);
                await _identity.Database.ExecuteSqlInterpolatedAsync($@"
                    DECLARE @result int;
                    EXEC @result = sp_getapplock @Resource = {reference}, @LockMode = 'Exclusive',
                        @LockOwner = 'Transaction', @LockTimeout = 15000;
                    IF @result < 0 THROW 51000, 'Enrollment lock unavailable', 1;", ct);
                var result = await action();
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (DbException)
            {
                throw new BillingException(BillingError.Unavailable);
            }
        }

        var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(reference) % Gates.Length];
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(15), ct))
        {
            throw new BillingException(BillingError.Unavailable);
        }
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
