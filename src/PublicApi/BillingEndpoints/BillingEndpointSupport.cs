using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointSupport
{
    public static string? UserName(HttpContext ctx) => ctx.User.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>Runs a Maxio-backed handler; a request the app cannot carry out becomes a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> handler, int successStatus = 200)
    {
        try
        {
            object? result = await handler();
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (MaxioException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Unauthorized() =>
        Results.Json(new { statusCode = 401, message = "No signed-in user." }, statusCode: 401);
}
