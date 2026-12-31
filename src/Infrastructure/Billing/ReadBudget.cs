using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Puts one deadline on a group of reads. The SDK's own timeout bounds a single attempt only.</summary>
internal static class ReadBudget
{
    public static async Task<T> RunAsync<T>(TimeSpan budget,
        TimeProvider clock,
        Func<CancellationToken, Task<T>> reads,
        CancellationToken callerToken)
    {
        using var deadline = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline.Token);

        try
        {
            return await reads(linked.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            throw new SubscriptionBillingException(SubscriptionBillingError.ProviderTimeout,
                "The billing provider did not answer in time.", innerException: ex);
        }
    }
}
