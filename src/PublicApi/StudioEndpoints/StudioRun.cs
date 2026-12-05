using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs one studio request: one total time budget for the whole request (the shopper app retries when it gets no
/// answer), and one mapping of every failure to a status and a reason, the same at every endpoint.
/// </summary>
public static class StudioRun
{
    /// <summary>The caller-visible budget for one studio request, across every Mindbody call and claim wait.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static async Task<IResult> ExecuteAsync(HttpContext http, Func<CancellationToken, Task<IResult>> handler)
    {
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Studio");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(Budget);
        var started = DateTime.UtcNow;
        try
        {
            var result = await handler(budget.Token);
            logger.LogInformation("{Method} {Path} ok in {Ms} ms", http.Request.Method, http.Request.Path, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (StudioException ex)
        {
            return Failure(http, logger, ex.StatusCode, ex.Reason, ex.Code, ex);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Failure(http, logger, 504, "The studio did not answer in time; repeat the request.", "studio_timeout", null);
        }
        catch (SdkTimeoutException ex)
        {
            return Failure(http, logger, 504, "The studio did not answer in time; repeat the request.", "studio_timeout", ex);
        }
        catch (SdkConnectionException ex)
        {
            return Failure(http, logger, 502, "The studio could not be reached.", "studio_unreachable", ex);
        }
        catch (ApiException ex)
        {
            return Failure(http, logger, 502, "The studio returned an answer that could not be used.", "studio_unavailable", ex);
        }
    }

    private static IResult Failure(HttpContext http, ILogger logger, int status, string reason, string? code, Exception? ex)
    {
        if (status >= 500) logger.LogError(ex, "{Path} failed: {Status} {Code}", http.Request.Path, status, code);
        else logger.LogWarning("{Path} refused: {Status} {Code} {Reason}", http.Request.Path, status, code, reason);
        return Results.Json(new { reason, code, traceId = http.TraceIdentifier }, statusCode: status);
    }
}
