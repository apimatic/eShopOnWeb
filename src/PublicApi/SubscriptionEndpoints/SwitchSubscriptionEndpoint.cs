using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionBody body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await SubscriptionEndpointSupport.RunAs(user, async name =>
                {
                    var request = new SwitchSubscriptionRequest { SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle };
                    var sub = await service.SwitchAsync(name, subscriptionId, body.PlanHandle, ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(sub) });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        throw new System.NotSupportedException("Handled by the route delegate.");
}

public class SwitchSubscriptionBody
{
    public string PlanHandle { get; set; } = "";
}
