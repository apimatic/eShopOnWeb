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
/// Cancels one of the shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users,
             ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var caller = await SubscriptionSupport.ResolveCallerAsync(user, users);
                if (caller == null) return Results.Unauthorized();
                var response = new SubscriptionResponse(System.Guid.NewGuid());
                try
                {
                    response.Subscription = await subscriptions.CancelAsync(caller, subscriptionId, ct);
                    return Results.Ok(response);
                }
                catch (BillingException ex)
                {
                    return SubscriptionSupport.ToResult(ex);
                }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
