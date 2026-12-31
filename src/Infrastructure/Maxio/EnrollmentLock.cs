using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Serialize the lookup/create sequence per customer, including across SQL-backed API instances.
public sealed class EnrollmentLock
{
    private readonly AppIdentityDbContext _identity;
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public EnrollmentLock(AppIdentityDbContext identity) => _identity = identity;

    internal async Task<IAsyncDisposable> AcquireAsync(string reference, CancellationToken ct)
    {
        if (!_identity.Database.IsSqlServer())
        {
            // Bounded storage even when many different shoppers use the in-memory demo.
            var gate = Gates[(uint)StringComparer.Ordinal.GetHashCode(reference) % Gates.Length];
            await gate.WaitAsync(ct);
            return new Lease(gate);
        }

        // The transaction only owns the application lock. Disposing it releases the lock.
        var transaction = await _identity.Database.BeginTransactionAsync(ct);
        try
        {
            await _identity.Database.ExecuteSqlInterpolatedAsync($@"
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={reference}, @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=15000;
                IF @result < 0 THROW 51000, 'Enrollment lock unavailable', 1;", ct);
            return transaction;
        }
        catch (DbException)
        {
            await transaction.DisposeAsync();
            throw new MaxioException(MaxioFailure.Unavailable);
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
