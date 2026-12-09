using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointSupport
{
    /// <summary>Everything one studio request does shares this deadline (it also stops when the caller disconnects).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>The caller identity always comes from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");

    public static async Task<T> WithBudgetAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time. Please try again.");
        }
    }
}
