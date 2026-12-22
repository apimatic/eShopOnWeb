using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions held by the authenticated user
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequestContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, IMaxioBillingService billingService) =>
            {
                return await HandleAsync(new SubscriptionRequestContext(user, billingService));
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequestContext context)
    {
        var response = new ListMySubscriptionsResponse();

        var identity = context.Identity;
        if (identity == null)
        {
            return Results.Challenge();
        }

        var subscriptions = await context.BillingService.GetSubscriptionsAsync(identity);
        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(SubscriptionMappings.MapSubscription(subscription));
        }

        return Results.Ok(response);
    }
}