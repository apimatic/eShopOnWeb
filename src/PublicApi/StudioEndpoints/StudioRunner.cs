using System;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs one studio request inside a total time budget and turns "the app cannot carry this out"
/// into a 4xx/5xx status with a reason.
/// </summary>
public static class StudioRunner
{
    /// <summary>The whole request, however many Mindbody calls it makes. The mobile app gives up before the SDK would.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public static string? Caller(HttpContext http) => http.User.Identity?.Name;

    public static async Task<IResult> RunAsync<T>(HttpContext http, Func<CancellationToken, Task<T>> work, Func<T, IResult> ok)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return ok(await work(cts.Token));
        }
        catch (StudioException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
        catch (UnknownOutcomeException ex)
        {
            var factory = (ILoggerFactory?)http.RequestServices.GetService(typeof(ILoggerFactory));
            factory?.CreateLogger("Studio").LogError(ex, "Unsettled studio write");
            return Fail(503, "The studio did not confirm the request in time. Please retry.");
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Fail(504, "The studio did not answer in time.");
        }
    }

    public static Task<IResult> FailAsync(int status, string message) => Task.FromResult(Fail(status, message));

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);
}
