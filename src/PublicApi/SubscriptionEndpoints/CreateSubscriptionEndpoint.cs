using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan. Repeating the request never creates a second subscription.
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
            .Produces<CreateSubscriptionResponse>()
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext,
        ISubscriptionService subscriptionService)
    {
        var subscriberDirectory = httpContext.RequestServices.GetRequiredService<ISubscriberDirectory>();
        var subscriber = await subscriberDirectory.FindAsync(httpContext.User.Identity?.Name);
        if (subscriber is null)
            return Results.Unauthorized();

        var result = await subscriptionService.SubscribeAsync(subscriber, request.PlanHandle ?? string.Empty,
            httpContext.RequestAborted);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Status = result.Status.ToString(),
            Subscription = result.Subscription is null ? null : _mapper.Map<SubscriptionDto>(result.Subscription)
        };

        switch (result.Status)
        {
            case SubscribeStatus.Created:
                response.Message = $"You are now subscribed to {result.Plan.Name}.";
                return Results.Created(MySubscriptionsRoute, response);
            case SubscribeStatus.AlreadySubscribed:
                response.Message = $"You are already subscribed to {result.Plan.Name}.";
                return Results.Ok(response);
            default:
                response.Message = $"Your subscription to {result.Plan.Name} is still being confirmed. " +
                                   "Check your subscriptions in a moment.";
                return Results.Accepted(MySubscriptionsRoute, response);
        }
    }
}
