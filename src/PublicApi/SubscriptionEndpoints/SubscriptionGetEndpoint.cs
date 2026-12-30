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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shows one of the signed-in shopper's subscriptions, with whether they owe anything on it
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, MaxioBilling billing, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    var userName = BillingEndpointHelpers.UserName(principal);
                    if (string.IsNullOrEmpty(userName)) return BillingEndpointHelpers.Refuse(401, "The token carries no user name.");
                    return Results.Ok(await billing.GetSubscriptionAsync(userName, subscriptionId, ct));
                });
            })
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}
