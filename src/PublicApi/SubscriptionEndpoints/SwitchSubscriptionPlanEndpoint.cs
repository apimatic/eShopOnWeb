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
/// Moves one of the caller's subscriptions to another plan (prorated). Repeating a completed switch returns
/// the subscription already on the new plan.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, httpContext, billing);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, HttpContext httpContext, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        response.Subscription = await billing.SwitchPlanAsync(httpContext.User, request.SubscriptionId, request.PlanHandle,
            httpContext.RequestAborted);
        return Results.Ok(response);
    }
}
