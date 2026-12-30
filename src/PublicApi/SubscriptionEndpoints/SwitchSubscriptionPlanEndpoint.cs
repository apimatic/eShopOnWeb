using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the calling shopper's subscriptions to another plan, effective immediately. Idempotent:
/// switching to the plan the subscription is already on succeeds without a change.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequestBody? body, HttpContext httpContext,
             UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await ShopperIdentityResolver.ResolveAsync(httpContext.User, userManager);
                if (shopper is null) return Results.Unauthorized();

                return await HandleAsync(new SwitchSubscriptionPlanRequest(shopper, subscriptionId, body?.PlanHandle, cancellationToken), billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SwitchSubscriptionPlanResponse(request.CorrelationId());

        var subscription = await billing.SwitchPlanAsync(request.Shopper, request.SubscriptionId, request.PlanHandle ?? string.Empty, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);

        return Results.Ok(response);
    }
}
