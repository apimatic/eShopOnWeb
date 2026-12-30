using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>From the route.</summary>
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move the subscription to (one of <c>GET /api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan, immediately (no proration; the new plan's
/// price applies from the next billing period). Repeating the request is safe.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, SubscriptionCallContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, [AsParameters] SubscriptionCallContext context) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, context);
            })
            .Produces<SubscriptionResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, SubscriptionCallContext context)
    {
        var account = await context.AccountResolver.ResolveAsync(context.User);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await context.Billing.SwitchPlanAsync(account, request.SubscriptionId, request.PlanHandle, context.CancellationToken);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(subscription) });
    }
}
