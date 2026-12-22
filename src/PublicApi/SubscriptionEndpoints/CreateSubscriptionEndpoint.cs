using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user (idempotently — a double-click never creates two customers or two subscriptions)
/// and confirms plan, price, state and next billing date back to the caller.
/// Answers 201 when the subscription was created by this call, 200 when it was already
/// in place.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
                await HandleAsync(request, subscriptionService))
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService)
    {
        var httpContext = _httpContextAccessor.HttpContext;

        // The JWT carries the caller's identity as ClaimTypes.Name (the username); the
        // Web project already treats that claim as the user id.
        var userId = httpContext?.User.Identity?.Name;
        if (string.IsNullOrEmpty(userId))
        {
            return Results.Unauthorized();
        }

        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required.",
            });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var result = await subscriptionService.SubscribeAsync(
            userId, request.PlanHandle, response.CorrelationId(), cancellationToken);

        response.Subscription = new SubscriptionDto
        {
            Id = result.Subscription.Id,
            PlanHandle = result.Subscription.PlanHandle,
            PlanName = result.Subscription.PlanName,
            State = result.Subscription.State,
            PriceInCents = result.Subscription.PriceInCents,
            Currency = result.Subscription.Currency,
            NextBillingDate = result.Subscription.NextBillingDate,
            Reference = result.Subscription.Reference,
            CreatedAt = result.Subscription.CreatedAt,
        };

        return result.AlreadyExisted
            ? Results.Ok(response)
            : Results.Created($"api/subscriptions/{result.Subscription.Id}", response);
    }
}