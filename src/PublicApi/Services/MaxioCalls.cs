using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Services;

internal static class MaxioCalls
{
    public static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(30);

    public static async Task<T> Bounded<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TotalBudget);

        try
        {
            return await call(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            throw new MaxioBudgetExceededException(ex);
        }
    }
}
