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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Set from the JWT, never from the body.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? UserName { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Subscribes the authenticated shopper to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
            {
                request.UserName = user.Identity?.Name;
                return await HandleAsync(request, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }


    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service, CancellationToken ct)
    {
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.SubscribeAsync(request.UserName, request.PlanHandle, ct)
        };
        return Results.Ok(response);
    }
}
