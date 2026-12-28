using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? UserName { get; init; }
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service) =>
                await HandleAsync(new SwitchSubscriptionRequest
                {
                    UserName = SubscriptionEndpointSupport.CallerName(user),
                    SubscriptionId = subscriptionId,
                    PlanHandle = body.PlanHandle,
                }, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service)
    {
        if (request.UserName is null) return Results.Unauthorized();
        try
        {
            var sub = await service.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? string.Empty, CancellationToken.None);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId(), sub));
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
