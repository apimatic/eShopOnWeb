using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointHelpers
{
    public static string GetBuyerId(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        var buyerId = user?.Identity?.Name
            ?? user?.FindFirstValue(ClaimTypes.Name)
            ?? user?.FindFirstValue("unique_name")
            ?? user?.FindFirstValue("name")
            ?? user?.FindFirstValue("preferred_username");

        if (string.IsNullOrWhiteSpace(buyerId))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A valid bearer token is required.");
        }

        return buyerId;
    }

    public static CancellationToken GetCancellationToken(HttpContext? httpContext)
    {
        return httpContext?.RequestAborted ?? CancellationToken.None;
    }
}
