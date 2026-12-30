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
/// Moves one of the calling shopper's subscriptions to another plan, effective immediately (prorated,
/// billing date kept). Repeating the request returns the subscription already on that plan.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal principal,
                UserManager<ApplicationUser> users, ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(principal, users);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(new SwitchSubscriptionPlanCommand(subscriber, subscriptionId, request, httpContext.RequestAborted), billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanCommand command, ISubscriptionBillingService billing)
    {
        var response = new SwitchSubscriptionPlanResponse(command.Request.CorrelationId());

        response.Subscription = await billing.SwitchPlanAsync(command.Subscriber, command.SubscriptionId,
            command.Request.PlanHandle, command.RequestAborted);

        return Results.Ok(response);
    }
}
