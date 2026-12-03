using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioEndpointSupport
{
    /// <summary>
    /// Runs one studio request inside its total time budget and answers failures with a 4xx/5xx and a reason, the same way
    /// on every endpoint. Nothing SDK-internal (type names, URLs) reaches the caller.
    /// </summary>
    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        var logger = http.RequestServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory f ? f.CreateLogger("Studio") : null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(StudioSetup.RequestBudget);
        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (OperationCanceledException)
        {
            return Error(504, "The studio did not answer in time.");
        }
        catch (Exception ex)
        {
            StudioException se;
            try { se = StudioErrors.Translate(ex, logger); }
            catch (Exception) { throw; }
            return Error(se.Status, se.Message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Content(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);

    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name ?? throw new StudioException(401, "No signed-in user.");

    /// <summary>Accepts yyyy-MM-dd (or a full ISO date-time, whose date part is used).</summary>
    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (v.Length > 10 && DateOnly.TryParseExact(v[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        throw new StudioException(400, $"'{name}' must be a date like 2026-12-31.");
    }
}
