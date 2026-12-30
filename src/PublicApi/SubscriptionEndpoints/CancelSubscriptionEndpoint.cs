using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the calling shopper's subscriptions immediately. Repeating the request returns the
/// already-canceled subscription.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(principal, users);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(new CancelSubscriptionCommand(subscriber, subscriptionId, httpContext.RequestAborted), billing);
            })
            .Produces<CancelSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionCommand command, ISubscriptionBillingService billing)
    {
        var response = new CancelSubscriptionResponse();

        response.Subscription = await billing.CancelAsync(command.Subscriber, command.SubscriptionId, command.RequestAborted);

        return Results.Ok(response);
    }
}
