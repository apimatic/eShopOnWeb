using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions, newest first.
/// Returns an empty list when the shopper has never subscribed.
/// The caller's identity comes from the JWT.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MaxioUserProfile, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal principal, IMaxioUserResolver userResolver, IMaxioBillingService billingService) =>
            {
                var user = await userResolver.ResolveAsync(principal);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(user, billingService);
            })
           .Produces<MySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioUserProfile user, IMaxioBillingService billingService)
    {
        var response = new MySubscriptionsResponse();

        var subscriptions = await billingService.GetSubscriptionsAsync(user);

        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromMaxio));

        return Results.Ok(response);
    }
}