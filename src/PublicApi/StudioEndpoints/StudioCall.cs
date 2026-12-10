using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Per-request helpers shared by the studio endpoints.</summary>
public static class StudioCall
{
    /// <summary>Whole-call budget, below what a mobile app typically waits. Enforced for every studio call.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>The caller's identity comes only from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name
            ? name
            : throw new Studio.StudioException(401, "The token carries no user name.");

    /// <summary>A read stops when the caller hangs up or the budget runs out.</summary>
    public static async Task<IResult> Read<T>(HttpContext http, Func<CancellationToken, Task<T>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return Results.Ok(await action(cts.Token));
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new Studio.StudioException(504, "The studio system did not answer in time.");
        }
    }

    /// <summary>
    /// A write runs on the budget alone: a caller that hangs up must not cut a write the provider may already
    /// be carrying out. Its retry then finds the record and gets the same success.
    /// </summary>
    public static async Task<IResult> Write<T>(int successStatus, Func<CancellationToken, Task<T>> action)
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return Results.Json(await action(cts.Token), statusCode: successStatus);
        }
        catch (OperationCanceledException)
        {
            throw new Studio.StudioException(504, "The studio system did not answer in time.", outcomeUnknown: true);
        }
    }
}
