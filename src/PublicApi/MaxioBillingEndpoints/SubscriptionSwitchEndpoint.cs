using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Switch one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint<IResult, int, SwitchPlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing) =>
                    await HandleAsync(subscriptionId, request, billing))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing)
    {
        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? request.Handle : request.PlanHandle;
        var subscription = await billing.SwitchPlanAsync(
            subscriptionId, planHandle, billing.RequestAborted);
        return Results.Ok(subscription);
    }
}
