using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs one studio request inside a single time budget and turns a <see cref="StudioException"/>
/// into the 4xx/5xx answer with a reason. The studio mobile app re-sends a request it gets no
/// answer to, so every request is answered (success or failure) within <see cref="Budget"/>.
/// </summary>
public static class StudioRun
{
    /// <summary>The whole request, however many studio calls it makes.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>A read: abandoned when the caller goes away.</summary>
    public static Task<IResult> ReadAsync<T>(ILogger logger, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work) =>
        RunAsync(logger, requestAborted, work);

    /// <summary>
    /// A write: NOT tied to the caller's connection. A caller that gave up and re-sends must find
    /// the first attempt finished (or its claim held), not cancelled half-way at the studio.
    /// </summary>
    public static Task<IResult> WriteAsync<T>(ILogger logger, Func<CancellationToken, Task<T>> work) =>
        RunAsync(logger, CancellationToken.None, work);

    private static async Task<IResult> RunAsync<T>(ILogger logger, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(Budget);
        try
        {
            return Results.Ok(await work(budget.Token));
        }
        catch (StudioException ex)
        {
            if (ex.StatusCode >= 500)
                logger.LogError(ex, "Studio request failed with {Status}", ex.StatusCode);
            else
                logger.LogInformation("Studio request refused with {Status}: {Reason}", ex.StatusCode, ex.Message);
            return Error(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            logger.LogError("Studio request did not finish within {Budget}", Budget);
            return Error(504, "The studio did not answer in time.");
        }
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);
}
