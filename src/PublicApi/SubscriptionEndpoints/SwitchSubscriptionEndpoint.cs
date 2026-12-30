using System;
using System.Linq;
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

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, PlanHandleBody body, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchSubscriptionRequest
                {
                    UserName = user.UserNameOf(), SubscriptionId = subscriptionId, PlanHandle = body.Resolved, Ct = ct
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, IMaxioSubscriptionService service)
    {
        var dto = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle, request.Ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId(), dto));
    }
}
