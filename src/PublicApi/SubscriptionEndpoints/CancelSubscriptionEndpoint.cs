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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelMySubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service) =>
                await HandleAsync(new CancelMySubscriptionRequest { SubscriptionId = subscriptionId, UserName = user.Identity!.Name! }, service))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelMySubscriptionRequest request, ISubscriptionService service)
    {
        var response = new SubscriptionDetailResponse(request.CorrelationId());
        response.Subscription = await service.CancelAsync(request.UserName, request.SubscriptionId);
        return Results.Ok(response);
    }
}
