using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Puts an overall deadline on a billing operation. Individual calls to the billing system are already
/// time-boxed and retried; this bounds the whole request so a slow provider cannot hold a caller indefinitely.
/// </summary>
public static class BillingCall
{
    /// <summary>Budget for read-only operations.</summary>
    public static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(30);

    /// <summary>Budget for subscribing, which is a sequence of several billing calls.</summary>
    public static readonly TimeSpan SubscribeDeadline = TimeSpan.FromSeconds(60);

    public static async Task<T> WithDeadlineAsync<T>(TimeSpan deadline, CancellationToken requestAborted, Func<CancellationToken, Task<T>> operation)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(deadline);

        try
        {
            return await operation(budget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            // Our deadline, not the caller going away. Every billing operation is idempotent, so retrying is safe.
            throw new BillingUnavailableException("The billing system did not respond in time. Please try again shortly.");
        }
    }
}
