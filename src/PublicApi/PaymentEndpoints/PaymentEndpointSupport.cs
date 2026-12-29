using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    /// <summary>The shopper's identity is the user name carried in the JWT (the same value <c>Order.BuyerId</c> uses).</summary>
    public static string BuyerId(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name
            ?? new[] { ClaimTypes.Name, "unique_name", "name", "sub" }.Select(t => user.FindFirst(t)?.Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        return name ?? throw new PaymentException(401, "The token carries no user name.", "NO_IDENTITY");
    }

    /// <summary>One mapping from failure kind to HTTP outcome for every payment endpoint.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { statusCode = ex.HttpStatus, message = ex.Message, code = ex.Code, outcomeUnknown = ex.OutcomeUnknown },
                statusCode: ex.HttpStatus);
        }
    }
}
