using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class ApiResults
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(System.Net.HttpStatusCode.Unauthorized, "unauthenticated", "Caller identity missing from token.");

    /// <summary>One mapping from failure kind to HTTP outcome for every payment endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message, debugId = ex.DebugId }, statusCode: (int)ex.Status);
        }
    }
}
