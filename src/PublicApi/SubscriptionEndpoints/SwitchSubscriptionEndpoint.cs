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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, SubscriptionCall>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanBody body, ClaimsPrincipal user, SubscriptionCaller caller, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchSubscriptionRequest { SubscriptionId = subscriptionId, PlanHandle = body.PlanHandle }, new SubscriptionCall(user, caller, ct));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, SubscriptionCall call)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        return await call.Caller.RunAsync("switch-subscription", request.CorrelationId(), call.User, async u =>
        {
            var sub = await call.Caller.Subscriptions.SwitchPlanAsync(u, request.SubscriptionId, request.PlanHandle, call.Ct);
            response.Subscription = SubscriptionDto.From(sub);
            return Results.Ok(response);
        });
    }
}

/// <summary>Body of the switch call.</summary>
public class SwitchPlanBody
{
    public string PlanHandle { get; set; } = string.Empty;
}
