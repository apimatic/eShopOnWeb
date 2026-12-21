using System;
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
/// Lists the subscriptions of the authenticated user (identity from the JWT),
/// reflected from their Maxio customer via GET /customers/lookup.json and
/// GET /customers/{id}/subscriptions.json. Users who have never subscribed get
/// an empty list.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(subscriptionService);
            })

           .Produces<MySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService subscriptionService)
    {
        try
        {
            var response = new MySubscriptionsResponse();

            var subscriptions = await subscriptionService.GetMySubscriptionsAsync();
            response.Subscriptions.AddRange(subscriptions);

            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            var mapped = SubscriptionEndpointResults.MapException(ex);
            if (mapped is not null)
            {
                return mapped;
            }

            throw;
        }
    }
}