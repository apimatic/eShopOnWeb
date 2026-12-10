using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The time one request to this API may spend on the studio system, retries and follow-up reads included.
/// </summary>
public static class StudioBudget
{
    public static readonly TimeSpan Total = TimeSpan.FromSeconds(25);

    /// <summary>A read also stops when the caller hangs up.</summary>
    public static CancellationTokenSource ForRead(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Total);
        return cts;
    }

    /// <summary>A write runs on the budget alone: a caller hanging up must not cut a write the studio is carrying out.</summary>
    public static CancellationTokenSource ForWrite() => new(Total);
}
