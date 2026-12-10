using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioError(string Code, string Reason, Guid CorrelationId);

internal static class StudioEndpointHelper
{
    /// <summary>
    /// Runs a studio operation inside the request budget. Anything the app cannot carry out is answered with
    /// a 4xx and a reason; the studio's own wording and internals never reach the shopper unfiltered.
    /// </summary>
    public static async Task<IResult> Run<T>(HttpContext http, Func<CancellationToken, Task<T>> action)
    {
        var correlation = Guid.NewGuid();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(StudioRegistration.RequestBudget);
        try
        {
            return Results.Ok(await action(cts.Token));
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Code, ex.Message, correlation), statusCode: ex.StatusCode);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            // our own budget ran out before the studio answered
            return Results.Json(new StudioError("studio_timeout",
                "The studio did not answer in time; try again shortly.", correlation), statusCode: 424);
        }
    }
}
