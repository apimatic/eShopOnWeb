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
/// Subscribe the signed-in shopper to a plan.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (SubscribeRequest request, MaxioBillingService billing) => await HandleAsync(request, billing))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioBillingService billing)
    {
        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? request.Handle : request.PlanHandle;
        var subscription = await billing.SubscribeAsync(planHandle, billing.RequestAborted);
        return Results.Ok(subscription);
    }
}
