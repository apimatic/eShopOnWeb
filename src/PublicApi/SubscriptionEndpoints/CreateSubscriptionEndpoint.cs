using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan: makes sure a Maxio customer exists for them,
/// enrolls them, and reports the resulting plan, price, state and next billing date.
/// Calling it again for a plan the shopper already holds returns the existing subscription rather
/// than creating a second one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, HttpContext httpContext) =>
            {
                var subscriber = SubscriptionEndpointsSupport.ResolveSubscriber(httpContext.User);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                request.Subscriber = subscriber;

                try
                {
                    return await HandleAsync(request, subscriptionService);
                }
                catch (Exception ex)
                {
                    return SubscriptionEndpointsSupport.ToResult(ex, _logger);
                }
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (request.Subscriber is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new
            {
                statusCode = StatusCodes.Status400BadRequest,
                message = "planHandle is required.",
            });
        }

        var subscription = await subscriptionService.SubscribeAsync(request.Subscriber, request.PlanHandle.Trim());

        response.Subscription = SubscriptionEndpointsSupport.ToDto(subscription);
        return Results.Created("/api/my-subscriptions", response);
    }
}