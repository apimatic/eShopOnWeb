using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                request.SubscriptionId = subscriptionId;
                request.UserName = user.Identity!.Name!;
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionDetailResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service)
    {
        var response = new SubscriptionDetailResponse(request.CorrelationId());
        response.Subscription = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle);
        return Results.Ok(response);
    }
}
