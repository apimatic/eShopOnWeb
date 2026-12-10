using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public static class CallerIdentity
{
    /// <summary>
    /// The buyer id of the authenticated caller: the user name carried by the JWT (the same id the storefront uses
    /// for baskets and orders). Never taken from the request body.
    /// </summary>
    public static string BuyerId(this ClaimsPrincipal user)
    {
        var name = user.Identity?.IsAuthenticated == true ? user.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new PaymentException(PaymentErrorCode.Validation, "The access token carries no user name.");
        return name;
    }
}
