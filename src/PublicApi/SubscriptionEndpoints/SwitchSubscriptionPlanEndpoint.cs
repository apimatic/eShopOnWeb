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
/// Moves one of the authenticated user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionBillingService service) =>
                {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, user, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, ClaimsPrincipal user, ISubscriptionBillingService service)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        var name = SubscriptionEndpointHelpers.UserName(user);
        if (name is null) return SubscriptionEndpointHelpers.Unauthorized(response);
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return SubscriptionEndpointHelpers.Failure(new SubscriptionBillingException(400, "planHandle is required."), response);
        try
        {
            response.Subscription = await service.SwitchAsync(name, request.SubscriptionId, request.PlanHandle.Trim(), CancellationToken.None);
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Failure(ex, response);
        }
    }
}
