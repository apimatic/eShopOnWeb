using System;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent per shopper and product family: repeating the
/// request (double-click, client retry) never creates a second Maxio customer or subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext, ISubscriptionService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, httpContext, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext, ISubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var userName = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        using var scope = _logger.BeginScope("CorrelationId:{CorrelationId}", request.CorrelationId());

        var result = await subscriptionService.SubscribeAsync(userName, request.PlanHandle, httpContext.RequestAborted);

        response.Status = result.Outcome switch
        {
            SubscribeOutcome.Created => "created",
            SubscribeOutcome.AlreadySubscribed => "already_subscribed",
            SubscribeOutcome.PendingConfirmation => "pending_confirmation",
            _ => throw new InvalidOperationException($"Unexpected subscribe outcome {result.Outcome}."),
        };
        response.SubscriptionReference = result.SubscriptionReference;
        response.Subscription = result.Subscription is null ? null : SubscriptionDto.From(result.Subscription);

        _logger.LogInformation("Subscribe request {CorrelationId} for plan {PlanHandle} settled as {Outcome} (subscription {SubscriptionId}, state {State}).",
            request.CorrelationId(), request.PlanHandle, response.Status, result.Subscription?.Id, result.Subscription?.State);

        return result.Outcome switch
        {
            SubscribeOutcome.Created => Results.Created("api/my-subscriptions", response),
            SubscribeOutcome.PendingConfirmation => Results.Accepted("api/my-subscriptions", response),
            _ => Results.Ok(response),
        };
    }
}
