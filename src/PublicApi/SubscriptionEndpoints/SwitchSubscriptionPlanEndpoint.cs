using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the calling shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ShopperContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, ShopperBillingIdentity identity, ISubscriptionBillingService billing, HttpContext httpContext) =>
            {
                request.SubscriptionId = subscriptionId;
                var shopper = await ShopperContext.ResolveAsync(user, identity, httpContext);
                return shopper is null ? Results.Unauthorized() : await HandleAsync(request, shopper, billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ShopperContext shopper, ISubscriptionBillingService billing)
    {
        var response = new SwitchSubscriptionPlanResponse(request.CorrelationId());
        var subscription = await billing.SwitchPlanAsync(shopper.Customer, request.SubscriptionId, request.PlanHandle ?? string.Empty, shopper.RequestAborted);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}
