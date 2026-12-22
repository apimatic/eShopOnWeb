using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated user, as recorded by Maxio.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionBillingService billingService, ClaimsPrincipal user) =>
            {
                return await HandleAsync(billingService, user);
            })
           .Produces<MySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService billingService, ClaimsPrincipal user)
    {
        var response = new MySubscriptionsResponse();

        var username = CurrentUser.GetUsername(user);
        if (!string.IsNullOrWhiteSpace(username))
        {
            var subscriptions = await billingService.GetSubscriptionsAsync(username);
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromMaxio));
        }

        return Results.Ok(response);
    }
}