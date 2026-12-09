using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The total time one shopper request may take (the mobile app resends when it gets no answer in time).
/// <see cref="Work"/> bounds the Mindbody calls and any claim wait; <see cref="Settle"/> ends a little later
/// and is the only token used to settle an unknown outcome after <see cref="Work"/> has fired.
/// </summary>
public sealed class StudioBudget : IDisposable
{
    public static readonly TimeSpan WorkLimit = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(22);

    private readonly CancellationTokenSource _work;
    private readonly CancellationTokenSource _settle;

    public StudioBudget(CancellationToken requestAborted)
    {
        _settle = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        _settle.CancelAfter(TotalLimit);
        _work = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        _work.CancelAfter(WorkLimit);
    }

    public CancellationToken Work => _work.Token;
    public CancellationToken Settle => _settle.Token;
    public bool Exhausted => _settle.IsCancellationRequested;

    public void Dispose()
    {
        _work.Dispose();
        _settle.Dispose();
    }
}
