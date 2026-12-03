using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// A shopper's subscription, with whether it is paid
/// </summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, MaxioBillingService billing, HttpContext http) =>
            {
                return await MaxioEndpointHelper.RunAsync(http, async ct => Results.Ok(await billing.GetOwnedPageAsync(subscriptionId, MaxioEndpointHelper.User(principal), ct)));
            })
            .WithTags("MaxioEndpoints");
    }
}
