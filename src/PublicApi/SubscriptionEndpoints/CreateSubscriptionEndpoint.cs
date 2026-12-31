using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using AutoMapper;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Safe to repeat.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, Shopper, ISubscriptionService>
{
    private readonly IMapper _mapper;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(IMapper mapper, ILogger<CreateSubscriptionEndpoint> logger)
    {
        _mapper = mapper;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                ISubscriptionService subscriptionService) =>
            {
                var shopper = await ShopperIdentity.ResolveAsync(principal, userManager);
                return shopper is null
                    ? Results.Unauthorized()
                    : await HandleAsync(request, shopper, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, Shopper shopper,
        ISubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = (int)HttpStatusCode.BadRequest,
                Message = "planHandle is required."
            });
        }

        // Not tied to the request being aborted: a subscribe that has started is allowed to finish.
        var result = await subscriptionService.SubscribeAsync(shopper, request.PlanHandle.Trim());

        _logger.LogInformation("Subscribe request {CorrelationId} finished: {Outcome}, subscription {SubscriptionId}",
            request.CorrelationId(), result.Outcome, result.Subscription?.Id);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription is null ? null : _mapper.Map<SubscriptionDto>(result.Subscription)
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Status = "subscribed";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcome.AlreadySubscribed:
                response.Status = "already_subscribed";
                return Results.Ok(response);
            default:
                response.Status = "pending_confirmation";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}
