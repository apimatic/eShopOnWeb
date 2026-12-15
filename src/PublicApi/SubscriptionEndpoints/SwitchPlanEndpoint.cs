using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionStatusResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, MaxioBillingService billing)
    {
        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? request.Handle : request.PlanHandle;
        var subscription = await billing.SwitchPlanAsync(
            request.SubscriptionId, planHandle, billing.RequestAborted);
        return Results.Ok(new SubscriptionStatusResponse(request.CorrelationId())
        {
            Subscription = subscription,
            Paid = subscription.Paid
        });
    }
}

public class SwitchPlanRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; }
    public string Handle { get; set; }
}
