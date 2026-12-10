using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared by the studio endpoints: runs a handler and turns a refusal into a 4xx/5xx answer with its reason.</summary>
public static class StudioEndpointSupport
{
    public static async Task<IResult> RunAsync(HttpContext http, Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (StudioException ex)
        {
            return Failure(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Failure(504, "The studio request ran out of time.");
        }
    }

    public static async Task<IResult> RunForUserAsync(HttpContext http, ClaimsPrincipal principal, StudioService studio, Func<ApplicationUser, Task<IResult>> handler) =>
        await RunAsync(http, async () =>
        {
            var user = await studio.RequireUserAsync(principal.FindFirstValue(ClaimTypes.Name));
            return await handler(user);
        });

    public static IResult Failure(int status, string reason) =>
        Results.Content(new ErrorDetails { StatusCode = status, Message = reason }.ToString(), "application/json", statusCode: status);
}
