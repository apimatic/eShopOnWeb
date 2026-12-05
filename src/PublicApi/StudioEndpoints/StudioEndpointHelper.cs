using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointHelper
{
    /// <summary>One budget for the whole request: token, every studio call and reconciliation included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static async Task<T> RunAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio took too long to answer. Try again.");
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;
}
