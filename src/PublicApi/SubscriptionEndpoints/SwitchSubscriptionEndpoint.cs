using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchPlanRequest, SubscriptionEndpointSupport>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, SubscriptionEndpointSupport support) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, support);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchPlanRequest request, SubscriptionEndpointSupport support) =>
        support.RunAsync(request.CorrelationId(), "switch plan", async caller =>
        {
            var sub = await support.Service.SwitchAsync(caller, request.SubscriptionId, request.PlanHandle ?? "", support.RequestAborted);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
