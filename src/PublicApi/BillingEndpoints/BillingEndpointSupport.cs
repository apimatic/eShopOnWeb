using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointSupport
{
    /// <summary>Runs a billing call and answers failures with a 4xx/5xx status and a reason.</summary>
    public static async Task<IResult> RunAsync<T>(Func<Task<T>> call, int successStatus = 200)
    {
        try
        {
            var result = await call();
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Reason(ex.Status, ex.Message);
        }
    }

    public static IResult Reason(int status, string message) => Results.Json(new { message }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT's name claim.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } n ? n : null;

    public static IResult Unauthenticated() => Reason(401, "A signed-in user is required.");
}
