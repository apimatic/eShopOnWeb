using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Runs a studio request inside its time budget and turns every failure into a 4xx/5xx with a reason.</summary>
public static class StudioResults
{
    /// <summary>The most one request may spend, Mindbody calls and waiting for an identical request included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Problem(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Problem(504, "The studio did not answer in time.");
        }
        catch (OperationCanceledException)
        {
            // The caller went away: nobody reads the answer.
            return Results.StatusCode(499);
        }
    }

    public static IResult Problem(int status, string reason) =>
        Results.Problem(detail: reason, statusCode: status, title: reason);

    public static async Task<T?> ReadBodyAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        try
        {
            return await request.ReadFromJsonAsync<T>(ct);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static IResult Unauthorized() => Problem(401, "Sign in to use the studio.");
}
