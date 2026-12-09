using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared plumbing of the studio endpoints: identity from the JWT, the request time budget and the 4xx answers.</summary>
public static class StudioEndpointSupport
{
    /// <summary>The caller's eShop user name, from the JWT only (never from the request).</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> Run(HttpContext http, Func<StudioBudget, Task<IResult>> work)
    {
        using var budget = new StudioBudget(http.RequestAborted);
        var log = http.RequestServices.GetService(typeof(ILogger<StudioException>)) as ILogger;
        try
        {
            return await work(budget);
        }
        catch (StudioException ex)
        {
            return Problem(ex.Status, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            log?.LogWarning("A studio request ran out of its time budget.");
            return Problem(424, "studio_timeout", "The studio did not answer in time. Please try again.");
        }
    }

    public static IResult Problem(int status, string code, string message) =>
        Results.Json(new { status, code, message }, statusCode: status);

    public static IResult NoName() => Problem(401, "unauthenticated", "The token does not identify a user.");
}
