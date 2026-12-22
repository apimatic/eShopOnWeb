using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans (and billable add-on components) offered by the configured
/// Maxio product family.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) => await HandleAsync(subscriptionService))
            .RequireAuthorization()
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        try
        {
            var plans = await subscriptionService.ListPlansAsync();
            var components = await subscriptionService.ListComponentsAsync();

            var response = new ListSubscriptionPlansResponse
            {
                Plans = plans.Select(SubscriptionPlanDto.FromProduct).ToList(),
                Components = components.Select(SubscriptionComponentDto.FromComponent).ToList(),
            };

            return Results.Ok(response);
        }
        catch (Exception ex) when (ex is MaxioApiException or SubscriptionValidationException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}