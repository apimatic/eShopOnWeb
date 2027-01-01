using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var caller = await SubscriptionSupport.ResolveCallerAsync(user, users);
                if (caller == null) return Results.Unauthorized();
                var response = new ListMySubscriptionsResponse(System.Guid.NewGuid());
                try
                {
                    response.Subscriptions.AddRange(await subscriptions.ListSubscriptionsAsync(caller, ct));
                    return Results.Ok(response);
                }
                catch (BillingException ex)
                {
                    return SubscriptionSupport.ToResult(ex);
                }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
