using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists all recurring subscriptions of the authenticated shopper, as recorded in Maxio.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ICurrentShopperAccessor, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                ICurrentShopperAccessor currentShopperAccessor,
                ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(currentShopperAccessor, subscriptionBillingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .RequireAuthorization()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ICurrentShopperAccessor currentShopperAccessor,
        ISubscriptionBillingService subscriptionBillingService)
    {
        var shopper = await currentShopperAccessor.GetAsync();
        if (shopper is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await subscriptionBillingService.GetSubscriptionsAsync(shopper);

            var response = new ListMySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
    }
}