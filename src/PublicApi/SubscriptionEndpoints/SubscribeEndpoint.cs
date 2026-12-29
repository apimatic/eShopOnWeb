using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan (idempotent: a repeat returns the existing live subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    private ClaimsPrincipal _user = new();

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service,
                ILogger<SubscribeEndpoint> logger, CancellationToken ct) =>
            {
                return await SubscriptionEndpointHelper.RunAsync(logger, async () =>
                {
                    var (sub, again) = await service.SubscribeAsync(user, request.PlanHandle, ct);
                    var body = new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again };
                    return again ? Results.Ok(body) : Results.Created($"api/my-subscriptions", body);
                });
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        var (sub, again) = await service.SubscribeAsync(_user, request.PlanHandle, CancellationToken.None);
        return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = sub, AlreadyApplied = again });
    }
}
