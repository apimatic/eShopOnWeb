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
/// Moves one of the signed-in shopper's subscriptions to another plan, effective immediately (the new price
/// is charged from the next billing period). Switching to the plan it is already on succeeds without a change.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, HttpContext, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext httpContext, SubscriptionBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, httpContext, billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<BillingErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, HttpContext httpContext, SubscriptionBillingService billing) =>
        BillingResults.Guard(httpContext, async () =>
        {
            var result = await billing.SwitchPlanAsync(httpContext.User, request.SubscriptionId, request.PlanHandle ?? string.Empty);
            return Results.Ok(new SwitchSubscriptionPlanResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.From(result.Subscription),
                Changed = result.Created,
            });
        });
}
