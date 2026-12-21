using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's Maxio subscriptions.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, BillingCustomer, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, UserManager<ApplicationUser> userManager,
             IMaxioSubscriptionService subscriptionService) =>
            {
                var customer = await SubscriptionCustomerResolver.ResolveAsync(context, userManager);
                if (customer is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(customer, subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(BillingCustomer customer, IMaxioSubscriptionService subscriptionService)
    {
        var subscriptions = await subscriptionService.GetSubscriptionsAsync(customer);
        return Results.Ok(ListMySubscriptionsResponse.FromModels(subscriptions));
    }
}
