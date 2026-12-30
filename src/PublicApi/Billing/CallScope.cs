using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The total time budget for every Maxio call made while serving one API request. Reads are also cut when
/// the caller disconnects; writes run on the budget alone, so a hang-up never aborts a write Maxio may
/// already be carrying out (its retry then finds the record).
/// </summary>
internal sealed class CallScope : IDisposable
{
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _reads;

    public CallScope(TimeSpan budget, CancellationToken callerAborted)
    {
        _deadline = new CancellationTokenSource(budget);
        _reads = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token, callerAborted);
    }

    public CancellationToken Read => _reads.Token;

    public CancellationToken Write => _deadline.Token;

    public void Dispose()
    {
        _reads.Dispose();
        _deadline.Dispose();
    }
}
