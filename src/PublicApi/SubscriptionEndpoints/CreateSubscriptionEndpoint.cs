using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint
    : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context, ISubscriptionService subscriptions) =>
            {
                return await HandleAsync(request, context, subscriptions);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext context,
        ISubscriptionService subscriptions)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required. GET api/subscription-plans lists the choices."
            });
        }

        var subscriber = await context.GetSubscriberAsync();
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptions.SubscribeAsync(subscriber, planHandle, context.RequestAborted);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription is null ? null : SubscriptionDto.From(result.Subscription)
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = "created";
                response.Message = "You are now subscribed.";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcome.AlreadySubscribed:
                response.Status = "already_subscribed";
                response.Message = "You already have this plan; nothing new was created.";
                return Results.Ok(response);
            default:
                response.Status = "pending";
                response.Message = "The billing system has not confirmed your subscription yet. "
                    + "Check your subscriptions before trying again.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}
