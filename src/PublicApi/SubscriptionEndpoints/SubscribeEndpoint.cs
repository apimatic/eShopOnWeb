using System;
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

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of one of the offered plans (see GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the caller to a plan (idempotent: repeating it returns the existing subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService service, IShopperDirectory directory, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(request, service, directory, user, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, IShopperDirectory directory,
        ClaimsPrincipal user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
            return Task.FromResult(Results.BadRequest(new { error = "planHandle is required." }));

        return SubscriptionEndpointSupport.RunAsync(user, directory, ct, async shopper =>
        {
            var view = await service.SubscribeAsync(shopper, request.PlanHandle.Trim(), ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(view) });
        });
    }
}
