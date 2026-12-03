using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Shared edge for the studio endpoints: the caller's identity comes from the JWT, the whole call has one time
/// budget, and every refusal is a 4xx (or 5xx for a provider fault) answer with a reason.
/// </summary>
public static class StudioEndpointRunner
{
    /// <summary>Whole-call budget; shorter than the SDK attempts x retries so the caller is answered first.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public static string? Identity(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) is { Length: > 0 } name ? name : null;

    public static async Task<IResult> RunAsync(HttpContext http, Func<string, CancellationToken, Task<object>> body)
    {
        var identity = Identity(http.User);
        if (identity is null) return Results.Json(new { status = 401, message = "The token carries no identity." }, statusCode: 401);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return Results.Ok(await body(identity, cts.Token));
        }
        catch (StudioException ex)
        {
            return Results.Json(new { status = ex.Status, message = ex.Message, code = ex.Code }, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { status = 504, message = "The studio system did not answer in time." }, statusCode: 504);
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(499); // the caller went away
        }
    }
}
