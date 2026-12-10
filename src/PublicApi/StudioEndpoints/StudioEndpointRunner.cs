using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Runs a studio endpoint under one deadline for the whole call (all its Mindbody calls share it) and turns
/// anything the app cannot carry out into a 4xx with a reason.
/// </summary>
public static class StudioEndpointRunner
{
    /// <summary>The number the caller actually gets: the mobile app must wait longer than this.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(25);

    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Deadline);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Refuse(ex.Status, ex.Code, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Refuse(424, "studio_timeout", "The studio system did not answer in time. Try again.");
        }
    }

    public static IResult Refuse(int status, string code, string message) =>
        Results.Json(new { message, code }, statusCode: status);

    /// <summary>The eShop user name in the caller's JWT.</summary>
    public static string ShopperKey(ClaimsPrincipal user) =>
        StudioClientService.ShopperKey(user.Identity?.Name ?? user.FindFirst(ClaimTypes.Name)?.Value);
}
