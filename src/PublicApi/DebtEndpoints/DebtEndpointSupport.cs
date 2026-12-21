using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

internal static class DebtEndpointSupport
{
    public const string Tag = "DebtEndpoints";

    /// <summary>The shopper's identity: the user name claim of their JWT (the same buyer ID baskets and orders use).</summary>
    public static string? BuyerId(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var buyerId = BuyerId(user);
        if (buyerId == null)
        {
            return Error(StatusCodes.Status401Unauthorized, "The access token does not identify a shopper.");
        }

        try
        {
            return await action(buyerId);
        }
        catch (DebtRequestException ex)
        {
            return Error(ex.StatusCode, ex.Reason);
        }
        catch (SpinwheelException ex)
        {
            var translated = DebtService.Translate(ex, "Spinwheel could not carry out the request");
            return Error(translated.StatusCode, translated.Reason);
        }
    }

    public static IResult Error(int statusCode, string reason) =>
        Results.Json(new DebtErrorResponse { StatusCode = statusCode, Reason = reason, Message = reason }, statusCode: statusCode);
}
