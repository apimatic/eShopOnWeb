using System.Linq;
using System.Security.Claims;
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
/// Lists the authenticated shopper's subscriptions from the billing system.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    private readonly ISubscriptionBillingService _billingService;

    public MySubscriptionsEndpoint(ISubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async Task<IResult> (ClaimsPrincipal user, UserManager<ApplicationUser> userManager) =>
            {
                var subscriber = await SubscriberIdentityResolver.ResolveAsync(user, userManager);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                var response = new MySubscriptionsResponse();
                var subscriptions = await _billingService.GetSubscriptionsAsync(subscriber.UserId);
                response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
                return Results.Ok(response);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}