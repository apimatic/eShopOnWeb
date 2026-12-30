using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The authenticated shopper a subscription request acts for, plus the request's abort signal.</summary>
public sealed record ShopperContext(BillingCustomer Customer, CancellationToken RequestAborted)
{
    /// <summary>Null when the token carries no usable identity (the endpoint answers 401).</summary>
    public static async Task<ShopperContext?> ResolveAsync(ClaimsPrincipal user, ShopperBillingIdentity identity, HttpContext httpContext)
    {
        var customer = await identity.ResolveAsync(user);
        return customer is null ? null : new ShopperContext(customer, httpContext.RequestAborted);
    }
}
