using System.Security.Claims;
using System.Threading;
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
/// Moves one of the authenticated shopper's subscriptions to another plan, effective immediately.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, BillingShopperResolver shoppers,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await shoppers.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();

                request.SubscriptionId = subscriptionId;
                request.Shopper = shopper;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var subscription = await billing.SwitchPlanAsync(request.Shopper, request.SubscriptionId, request.PlanHandle, request.CancellationToken);

        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}
