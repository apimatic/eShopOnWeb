using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>One home for the total budget applied to every Maxio call made on a request.</summary>
public static class MaxioCallBudget
{
    public static readonly TimeSpan Total = TimeSpan.FromSeconds(50);

    public static CancellationTokenSource Create(CancellationToken requestAborted)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        source.CancelAfter(Total);
        return source;
    }
}
