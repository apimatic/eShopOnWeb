using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi;

public static class PaymentEndpointHelpers
{
    public static string GetBuyerId(HttpContext httpContext)
    {
        var identity = httpContext.User?.FindFirst(ClaimTypes.Name)?.Value
            ?? httpContext.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new PaymentValidationException("An authenticated shopper identity is required.");
        }
        return identity;
    }
}
