using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one home for the total time budget of a Maxio call chain.
/// <c>MaxioAdvancedBillingClientOptions.Timeout</c> bounds a single attempt; only a
/// <see cref="CancellationToken"/> bounds a whole call — and services that make several
/// SDK calls (the plans page loop, the subscribe flow) add their bounds up. Every
/// service operation wraps its whole call chain in <see cref="Bounded"/>, linked to the
/// caller's token (the HTTP request's abort token), so a disconnected client also stops
/// the outbound work and the budget is one value in one place.
/// </summary>
internal static class SdkCallBudget
{
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(30);

    public static async Task<T> Bounded<T>(
        Func<CancellationToken, Task<T>> call,
        CancellationToken callerToken,
        TimeSpan? budget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget ?? DefaultBudget);
        return await call(cts.Token);
    }
}