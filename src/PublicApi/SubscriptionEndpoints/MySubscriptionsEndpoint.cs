using System;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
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
/// Lists the authenticated user's subscriptions from Maxio.
/// </summary>
public class MySubscriptionsEndpoint
    : IEndpoint<IResult, GetMySubscriptionsRequest, ISubscriptionBillingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionBillingService service) =>
            {
                return await HandleAsync(new GetMySubscriptionsRequest(), service, user);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        GetMySubscriptionsRequest request,
        ISubscriptionBillingService service,
        ClaimsPrincipal user)
    {
        var userId = user.GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return SubscriptionEndpointResults.Error(
                401,
                "The authenticated user identity was not present in the token.");
        }

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(userId);
            var response = new GetMySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        }
        catch (Exception ex) when (ex is MaxioApiException or HttpRequestException or TaskCanceledException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
