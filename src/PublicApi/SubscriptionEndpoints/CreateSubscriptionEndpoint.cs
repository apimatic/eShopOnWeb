using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a Maxio plan. Repeated calls are safe:
/// an existing subscription for the same shopper and plan is returned as-is.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly ShopperResolver _shopperResolver;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ISubscriptionService subscriptions, ShopperResolver shopperResolver,
        IHttpContextAccessor httpContextAccessor, ILogger<CreateSubscriptionEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _shopperResolver = shopperResolver;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request) => await HandleAsync(request))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request)
    {
        try
        {
            var cancellationToken = RequestAborted;
            if (request is null || string.IsNullOrWhiteSpace(request.PlanHandle))
            {
                return Results.BadRequest(new { error = "planHandle is required." });
            }

            var shopper = await _shopperResolver.ResolveAsync(CurrentUser);
            var result = await _subscriptions.SubscribeAsync(shopper, request.PlanHandle, cancellationToken);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                Created = result.Created
            };

            return result.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointErrors.ToResult(ex, _logger, nameof(CreateSubscriptionEndpoint));
        }
    }

    private ClaimsPrincipal CurrentUser =>
        _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    private CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}
