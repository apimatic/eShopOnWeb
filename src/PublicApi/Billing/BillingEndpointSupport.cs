using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Shared by the billing endpoints: identity from the JWT and the 4xx answer for a refused request.</summary>
public static class BillingEndpointSupport
{
    public static string UserName(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Results.Json(new ErrorDto(ex.Message), statusCode: ex.StatusCode);
        }
    }
}
