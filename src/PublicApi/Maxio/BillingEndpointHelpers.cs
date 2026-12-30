using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Shared pieces for the billing endpoints: identity from the JWT and the 4xx/5xx-with-a-reason answer.</summary>
public static class BillingEndpointHelpers
{
    /// <summary>The caller's identity: the Name claim of the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    public static IResult Refuse(int status, string reason) =>
        Results.Problem(detail: reason, statusCode: status, title: reason);

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Refuse(ex.Status, ex.Message);
        }
    }
}
