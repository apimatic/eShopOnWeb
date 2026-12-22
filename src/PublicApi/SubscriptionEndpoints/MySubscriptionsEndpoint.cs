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
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated shopper. Returns an empty list when the
/// shopper has no Maxio customer yet; never creates one (read-only).
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, ClaimsPrincipal caller) =>
                await HandleAsync(subscriptionService, caller))
            .RequireAuthorization()
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, ClaimsPrincipal caller)
    {
        try
        {
            var subscriptions = await subscriptionService.GetMySubscriptionsAsync(
                SubscriptionCaller.GetUserName(caller) ?? string.Empty);

            var response = new MySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionDto.FromSubscription).ToList(),
            };

            return Results.Ok(response);
        }
        catch (Exception ex) when (ex is MaxioApiException or SubscriptionUserNotFoundException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}