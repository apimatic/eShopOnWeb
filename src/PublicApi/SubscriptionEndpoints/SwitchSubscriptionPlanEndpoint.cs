using System;
using System.Collections.Generic;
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

/// <summary>Moves one of the shopper's subscriptions to another plan.</summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchBody body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var name = SubscriptionEndpointHelpers.UserName(user);
                if (string.IsNullOrWhiteSpace(name)) return SubscriptionEndpointHelpers.Unauthenticated();
                if (body.Resolved is null)
                    return Results.BadRequest(new { message = "The new plan handle is required (newPlanHandle)." });
                return await HandleAsync(new SubscriptionRequest
                {
                    UserName = name, SubscriptionId = subscriptionId, PlanHandle = body.Resolved
                }, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var subscription = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle!, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
    }
}
