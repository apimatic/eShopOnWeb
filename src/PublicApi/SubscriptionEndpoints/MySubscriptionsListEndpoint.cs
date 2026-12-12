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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions as Maxio (the billing system of record) reports them.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, BillingUser, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
             SubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                var user = await BillingUserResolver.ResolveAsync(principal, userManager);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(user, subscriptionService, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(BillingUser user, SubscriptionService subscriptionService) =>
        HandleAsync(user, subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(BillingUser user, SubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var result = await subscriptionService.GetMySubscriptionsAsync(user, cancellationToken);

        response.Subscriptions.AddRange(result.Subscriptions.Select(SubscriptionDto.From));
        response.PendingConfirmations = result.PendingConfirmations;

        return Results.Ok(response);
    }
}
