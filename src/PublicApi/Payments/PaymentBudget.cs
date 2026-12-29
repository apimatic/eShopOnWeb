using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// The total time one payment operation may spend at PayPal (the SDK timeout is per attempt, not per call).
/// Writes run on the budget alone so a caller hanging up never cuts a write PayPal may already be carrying out;
/// the caller's retry then settles against PayPal's record.
/// </summary>
public sealed class PaymentBudget : IDisposable
{
    public static readonly TimeSpan Total = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _cts;
    private PaymentBudget(CancellationTokenSource cts) => _cts = cts;
    public CancellationToken Token => _cts.Token;
    public static PaymentBudget ForWrite() => new(new CancellationTokenSource(Total));
    public static PaymentBudget ForRead(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Total);
        return new PaymentBudget(cts);
    }
    public void Dispose() => _cts.Dispose();
}
