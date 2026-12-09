using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioEndpointHelper
{
    /// <summary>
    /// Runs a studio endpoint. When the app cannot carry out the request the answer is a 4xx (or, when the
    /// studio service itself fails, a 5xx) with the reason in the project's ErrorDetails shape.
    /// </summary>
    public static async Task<IResult> Run(CancellationToken requestAborted, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (StudioException ex)
        {
            return Error(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Error(504, "The studio service did not answer in time.");
        }
    }

    public static IResult Error(int statusCode, string message) =>
        Results.Json(new ErrorDetails { StatusCode = statusCode, Message = message }, statusCode: statusCode);

    /// <summary>A recorded answer, replayed exactly.</summary>
    public static IResult Json(string json) => Results.Content(json, "application/json");

    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new StudioException(401, "You must be signed in.");
}
