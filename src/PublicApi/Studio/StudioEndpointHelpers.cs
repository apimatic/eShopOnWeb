using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioErrorDto(string Reason);

/// <summary>Shared by every studio endpoint: the one place a failure becomes a status and a reason.</summary>
public static class StudioEndpointHelpers
{
    /// <summary>The caller's identity comes from the validated JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name)?.Trim();

    public static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<IResult>> handler)
    {
        using var budget = StudioGateway.Budget(http.RequestAborted);
        try
        {
            return await handler(budget.Token);
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioErrorDto(ex.Message), statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new StudioErrorDto("The studio system did not answer in time."), statusCode: 504);
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(499);
        }
    }

    public static IResult Bad(string reason) => Results.Json(new StudioErrorDto(reason), statusCode: 400);
}
