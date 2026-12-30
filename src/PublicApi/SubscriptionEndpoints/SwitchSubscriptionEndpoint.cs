using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ClaimsPrincipal, SubscriptionFacade>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionBody body, ClaimsPrincipal user, SubscriptionFacade facade) =>
                await HandleAsync(new SwitchSubscriptionRequest { SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle }, user, facade))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ClaimsPrincipal user, SubscriptionFacade facade) =>
        facade.SwitchAsync(user, request.SubscriptionId, request.PlanHandle, s => Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = s }));
}

public class SwitchSubscriptionBody
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}
