using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. Idempotent per (caller, plan): a repeated
/// request never creates a second customer or subscription.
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
            {
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        // The caller's identity comes from the token; this app's JWTs carry the username (an
        // e-mail address) in the Name claim and no NameIdentifier.
        var userName = _httpContextAccessor.HttpContext?.User.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        // Propagate the request's cancellation so a disconnected client stops the outbound provider work.
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var result = await subscriptionService.SubscribeAsync(userName, request.PlanHandle, cancellationToken);

        response.Subscription = ToDto(result.Subscription);
        response.AlreadyExisted = result.AlreadyExisted;

        return result.AlreadyExisted
            ? Results.Ok(response)
            : Results.Created("api/subscriptions", response);
    }

    internal static SubscriptionDto ToDto(Subscription subscription) => new SubscriptionDto
    {
        Id = subscription.Id,
        State = subscription.State,
        NextBillingAt = subscription.NextBillingAt,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents.HasValue ? subscription.PriceInCents.Value / 100m : null,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        Reference = subscription.Reference,
        CustomerId = subscription.CustomerId
    };
}