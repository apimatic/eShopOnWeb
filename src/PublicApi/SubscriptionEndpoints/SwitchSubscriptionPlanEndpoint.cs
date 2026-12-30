using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan, immediately (prorated within the current period).
/// Switching to the plan the subscription is already on returns it unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanSelectionRequestBody body, ClaimsPrincipal user, ShopperIdentityResolver shoppers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await shoppers.ResolveAsync(user);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new SwitchSubscriptionPlanRequest(caller, subscriptionId, body.PlanHandle, cancellationToken), billing);
            })
            .Produces<SubscriptionResponse>()
            .Produces<BillingErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<BillingErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags(SubscriptionEndpointTags.Tag);
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        response.Subscription = await billing.SwitchPlanAsync(
            request.Caller, request.SubscriptionId, request.PlanHandle ?? string.Empty, request.CancellationToken);

        return Results.Ok(response);
    }
}
