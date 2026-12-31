using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext, ISubscriptionService>
{
    private const string MySubscriptionsRoute = "api/my-subscriptions";

    private readonly IMapper _mapper;

    public CreateSubscriptionEndpoint(IMapper mapper)
    {
        _mapper = mapper;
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
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext, ISubscriptionService subscriptionService)
    {
        // Who is subscribing comes from the token alone, never from the request.
        if (httpContext.User.Identity?.Name is not { Length: > 0 } userName)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(userName, request.PlanHandle, httpContext.RequestAborted);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = _mapper.Map<SubscriptionDto?>(result.Subscription)
        };
        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Result = "created";
                response.Message = $"You are now subscribed to {result.Plan.Name}.";
                return Results.Created(MySubscriptionsRoute, response);

            case SubscribeOutcome.AlreadySubscribed:
                response.Result = "already_subscribed";
                response.Message = $"You already have a subscription to {result.Plan.Name}. No new one was created.";
                return Results.Ok(response);

            default:
                response.Result = "pending";
                response.Message = $"Your subscription to {result.Plan.Name} is being confirmed. Check {MySubscriptionsRoute} in a few minutes.";
                return Results.Accepted(MySubscriptionsRoute, response);
        }
    }
}
