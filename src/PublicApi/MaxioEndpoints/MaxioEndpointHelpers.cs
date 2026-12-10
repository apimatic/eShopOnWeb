using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

internal static class MaxioEndpointHelpers
{
    /// <summary>The caller's identity comes from the JWT name claim only.</summary>
    public static string? CallerName(HttpContext http) => http.User.FindFirstValue(ClaimTypes.Name);

    public static IResult Failure(MaxioFailure f) =>
        Results.Json(new { statusCode = f.StatusCode, message = f.Message }, statusCode: f.StatusCode);

    /// <summary>Runs a gateway call for the signed-in caller and turns a refused request into its 4xx/5xx answer.</summary>
    public static async Task<IResult> RunAsync(HttpContext http, Func<string, Task<IResult>> action)
    {
        var name = CallerName(http);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        return await RunAsync(() => action(name));
    }

    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (MaxioFailure f)
        {
            return Failure(f);
        }
    }
}
