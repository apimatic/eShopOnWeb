using System;
using System.Linq;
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
/// Lists the subscriptions of the authenticated shopper (the Maxio customer keyed on the
/// caller's user name). Returns an empty list when the shopper has never subscribed.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ClaimsPrincipal>
{
    private readonly ShopperResolver _shopperResolver;
    private readonly IMaxioSubscriptionService _subscriptionService;

    public MySubscriptionListEndpoint(ShopperResolver shopperResolver, IMaxioSubscriptionService subscriptionService)
    {
        _shopperResolver = shopperResolver;
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user) =>
            {
                return await HandleAsync(user);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user)
    {
        var shopper = await _shopperResolver.ResolveAsync(user);
        if (shopper is null)
        {
            return Results.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse();

        var subscriptions = await _subscriptionService.GetCustomerSubscriptionsAsync(shopper.Reference);
        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(SubscriptionDto.FromSubscription(subscription));
        }

        return Results.Ok(response);
    }
}