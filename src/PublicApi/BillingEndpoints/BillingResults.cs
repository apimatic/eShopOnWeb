using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingResults
{
    public const string Scheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The signed-in shopper's user name, taken from the JWT.</summary>
    public static string? UserName(this ClaimsPrincipal principal) => principal.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a handler; every refusal answers its 4xx/5xx status with a reason instead of reaching the 500 path.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException ex)
        {
            return Refuse(ex.StatusCode, ex.Message);
        }
        catch (UnknownOutcomeException)
        {
            return Refuse(503, "Could not confirm the outcome with the billing provider, check and retry.");
        }
    }

    public static IResult Refuse(int status, string message) =>
        Results.Text(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);

    public static IResult Unauthenticated(this ClaimsPrincipal p, out string user)
    {
        user = p.UserName() ?? string.Empty;
        return user.Length == 0 ? Refuse(401, "The token carries no user name.") : null!;
    }
}
