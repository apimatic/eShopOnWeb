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
/// Lists the subscription plans (Maxio products) available in the configured
/// Maxio product family. Backed by GET /product_families.json and
/// GET /product_families/{id}/products.json in the Maxio API.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(subscriptionService);
            })

           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService subscriptionService)
    {
        try
        {
            var response = new ListSubscriptionPlansResponse();

            var plans = await subscriptionService.ListPlansAsync();
            response.SubscriptionPlans.AddRange(plans);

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