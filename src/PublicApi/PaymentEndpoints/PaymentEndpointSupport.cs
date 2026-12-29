using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared auth attributes and the one place payment failures become HTTP answers.</summary>
internal static class PaymentEndpointSupport
{
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "UNAUTHENTICATED", "No identity on the token.");

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { code = ex.Code, message = ex.Message, debugId = ex.DebugId }, statusCode: ex.StatusCode);
        }
        catch (DbUpdateException)
        {
            return Results.Json(new { code = "CONFLICT", message = "The request conflicted with another change; retry." }, statusCode: 409);
        }
    }
}
