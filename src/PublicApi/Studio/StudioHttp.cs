using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What every studio endpoint shares: the time budget, the answer for a failure, the caller's identity.</summary>
public static class StudioHttp
{
    /// <summary>The most one request may take, Mindbody calls and retries included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public static IResult Error(int status, string message)
        => Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    public static string? UserName(ClaimsPrincipal user)
        => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static long ParseId(string? value, string name)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new StudioException(400, $"{name} must be a positive number.");
        return id;
    }

    public static async Task<IResult> RunAsync(
        CancellationToken requestAborted, ILogger logger, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            if (ex.Status >= 500) logger.LogWarning(ex, "Studio request failed ({Status})", ex.Status);
            return Error(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Error(504, "The studio did not answer in time; try again.");
        }
    }
}
