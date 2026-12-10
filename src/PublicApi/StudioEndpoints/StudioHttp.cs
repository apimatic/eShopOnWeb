using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared endpoint plumbing: the call budget and the 4xx/5xx answer with a reason.</summary>
public static class StudioHttp
{
    /// <summary>
    /// The whole request gets this long. The mobile app resends when it hears nothing, so we answer first.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public static async Task<IResult> Execute<T>(HttpContext http, bool write, Func<CancellationToken, Task<T>> work)
    {
        // A read stops when the caller hangs up; a write is never cut short by it: the caller's retry finds the record.
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return Results.Ok(await work(cts.Token));
        }
        catch (StudioException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (write || !http.RequestAborted.IsCancellationRequested)
        {
            return Fail(504, "The studio did not answer in time. Try again.");
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(499);
        }
    }

    public static IResult Fail(int status, string reason)
        => Results.Json(new { statusCode = status, message = reason }, statusCode: status);
}
