using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentHttpHelpers
{
    public static string? GetBuyerId(HttpContext context)
    {
        var user = context.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return user.Identity.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }

    public static bool IsAdministrator(HttpContext context) =>
        context.User?.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) == true;

    public static IResult FromException(PaymentException ex) =>
        Results.Json(
            new
            {
                statusCode = ex.StatusCode,
                code = ex.Code,
                message = ex.Message,
                isUnknownOutcome = ex.IsUnknownOutcome
            },
            statusCode: ex.StatusCode);
}
