using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's Maxio subscriptions.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user,
                   UserManager<ApplicationUser> userManager,
                   ISubscriptionService subscriptionService,
                   CancellationToken cancellationToken) =>
            {
                var appUser = await userManager.FindByNameAsync(user.Identity?.Name ?? string.Empty);
                if (appUser is null)
                {
                    return Results.Unauthorized();
                }

                var request = new ListMySubscriptionsRequest { UserId = appUser.Id };
                return await HandleAsync(request, subscriptionService, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        ListMySubscriptionsRequest request,
        ISubscriptionService subscriptionService) =>
        HandleAsync(request, subscriptionService, CancellationToken.None);

    private async Task<IResult> HandleAsync(
        ListMySubscriptionsRequest request,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        var subscriptions = await subscriptionService.GetSubscriptionsAsync(
            request.UserId!,
            cancellationToken);

        var response = new ListMySubscriptionsResponse(Guid.NewGuid());
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
        return Results.Ok(response);
    }
}