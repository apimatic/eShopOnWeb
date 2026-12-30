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
/// Subscribes the calling shopper to a plan. Idempotent: repeating the request (double click, retry, two
/// tabs) returns the same live subscription instead of creating another one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(principal, users);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(new SubscribeCommand(subscriber, request, httpContext.RequestAborted), billing);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeCommand command, ISubscriptionBillingService billing)
    {
        var response = new CreateSubscriptionResponse(command.Request.CorrelationId());

        response.Subscription = await billing.SubscribeAsync(command.Subscriber, command.Request.PlanHandle, command.RequestAborted);

        return Results.Ok(response);
    }
}
