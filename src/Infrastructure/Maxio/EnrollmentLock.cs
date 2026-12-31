using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Serialize the customer lookup through enrollment, including requests for different plans.
internal sealed class EnrollmentLock : IAsyncDisposable
{
    // Bounded storage for the single-process in-memory provider.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim? _gate;
    private readonly IDbContextTransaction? _transaction;

    private EnrollmentLock(SemaphoreSlim gate) => _gate = gate;
    private EnrollmentLock(IDbContextTransaction transaction) => _transaction = transaction;

    public static async Task<EnrollmentLock> AcquireAsync(AppIdentityDbContext context, string reference,
        CancellationToken ct)
    {
        if (!context.Database.IsSqlServer())
        {
            var gate = Gates[(uint)reference.GetHashCode() % Gates.Length];
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), ct))
                throw new BillingException(BillingFailure.Unavailable);
            return new EnrollmentLock(gate);
        }

        // All API instances sharing the Identity database use the same transaction-scoped lock.
        // No data is written. Disposing the transaction releases the lock even on failure.
        var transaction = await context.Database.BeginTransactionAsync(ct);
        try
        {
            await context.Database.ExecuteSqlInterpolatedAsync($@"
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = {reference}, @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 20000;
                IF @result < 0 THROW 51000, 'Enrollment lock unavailable', 1;", ct);
            return new EnrollmentLock(transaction);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _gate?.Release();
        if (_transaction != null) await _transaction.DisposeAsync();
    }
}
