using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. The Maxio customer for the shopper is
/// created on demand (idempotently, keyed on the user name), and re-submitting the same
/// request returns the shopper's existing subscription instead of creating a duplicate.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscriptionCreateRequest, ClaimsPrincipal>
{
    private readonly ShopperResolver _shopperResolver;
    private readonly IMaxioSubscriptionService _subscriptionService;

    public SubscriptionCreateEndpoint(ShopperResolver shopperResolver, IMaxioSubscriptionService subscriptionService)
    {
        _shopperResolver = shopperResolver;
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscriptionCreateRequest request, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, user);
            })
            .Produces<SubscriptionCreateResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionCreateResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCreateRequest request, ClaimsPrincipal user)
    {
        var shopper = await _shopperResolver.ResolveAsync(user);
        if (shopper is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle) && request.ProductId is null)
        {
            return Results.BadRequest(new
            {
                error = "Either 'productHandle' or 'productId' is required to identify the plan to subscribe to."
            });
        }

        var outcome = await _subscriptionService.SubscribeAsync(new SubscribeCommand(
            shopper.Reference,
            shopper.Email,
            shopper.FirstName,
            shopper.LastName,
            request.ProductId,
            request.ProductHandle,
            request.PricePointHandle));

        var response = new SubscriptionCreateResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.FromSubscription(outcome.Subscription),
            Created = outcome.Created
        };

        return outcome.Created
            ? Results.Created($"/api/subscriptions/{outcome.Subscription.Id}", response)
            : Results.Ok(response);
    }
}