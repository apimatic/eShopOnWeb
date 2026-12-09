using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointBase
{
    /// <summary>One budget for a whole call, however many SDK calls and retries it makes.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string UserName(HttpContext ctx) =>
        ctx.User.FindFirst(ClaimTypes.Name)?.Value
        ?? throw new BillingException(401, "The token carries no user name.");

    public static async Task<IResult> Run(HttpContext ctx, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }
}
