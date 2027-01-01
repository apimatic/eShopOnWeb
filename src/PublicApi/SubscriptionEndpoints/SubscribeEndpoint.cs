using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionBillingService service) =>
                await HandleAsync(request, user, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionBillingService service)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        var name = SubscriptionEndpointHelpers.UserName(user);
        if (name is null) return SubscriptionEndpointHelpers.Unauthorized(response);
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return SubscriptionEndpointHelpers.Failure(new SubscriptionBillingException(400, "planHandle is required."), response);
        try
        {
            response.Subscription = await service.SubscribeAsync(name, request.PlanHandle.Trim(), CancellationToken.None);
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Failure(ex, response);
        }
    }
}
