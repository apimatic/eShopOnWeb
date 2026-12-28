using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class CommonEndpointSupport
{
    /// <summary>The caller's identity always comes from the token (the same username eShop stores as Order.BuyerId).</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(System.Net.HttpStatusCode.Unauthorized, "UNAUTHENTICATED", "The token carries no user name.");

    public const string Jwt = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}
