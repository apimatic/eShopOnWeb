using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Debts;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Shared plumbing for the debt endpoints: the caller's identity and the one failure → 4xx translation.</summary>
public static class DebtEndpointSupport
{
    public const string Tag = "DebtEndpoints";

    /// <summary>The shopper is the user name the JWT carries (the same identity the basket and orders use).</summary>
    public static string? ShopperName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    public static IResult Error(int statusCode, string reason) =>
        Results.Json(new DebtErrorResponse(statusCode, reason), statusCode: statusCode);

    /// <summary>Runs a debt-manager call, turning a request it cannot carry out into a 4xx with its reason.</summary>
    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var shopper = ShopperName(user);
        if (shopper is null)
            return Error(StatusCodes.Status401Unauthorized, "The sign-in token does not name a shopper.");

        try
        {
            return await action(shopper);
        }
        catch (DebtManagerException ex)
        {
            return Error(ex.StatusCode, ex.Reason);
        }
    }
}
