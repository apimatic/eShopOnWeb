using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// The time one request may spend reading from the billing provider, shared by all of its reads. Only time
/// spent inside a read counts, so waiting for a write does not use it up.
/// </summary>
internal sealed class ProviderReadBudget
{
    private readonly CancellationToken _callerToken;
    private TimeSpan _remaining;

    public ProviderReadBudget(TimeSpan total, CancellationToken callerToken)
    {
        _remaining = total;
        _callerToken = callerToken;
    }

    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read)
    {
        _callerToken.ThrowIfCancellationRequested();
        if (_remaining <= TimeSpan.Zero)
        {
            throw TimedOut(null);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_callerToken);
        cts.CancelAfter(_remaining);
        var elapsed = Stopwatch.StartNew();
        try
        {
            return await read(cts.Token);
        }
        catch (OperationCanceledException ex) when (!_callerToken.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
        finally
        {
            _remaining -= elapsed.Elapsed;
        }
    }

    private static BillingException TimedOut(Exception? innerException) =>
        new(BillingFailure.TimedOut, "The billing provider took too long to answer. Please try again.", innerException);
}
