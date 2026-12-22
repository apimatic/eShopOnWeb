using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans available for enrollment.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            async (ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(subscriptionBillingService);
            })
           .RequireAuthorization()
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            var plans = await subscriptionBillingService.GetSubscriptionPlansAsync();

            var response = new ListSubscriptionPlansResponse
            {
                SubscriptionPlans = plans.Select(Map).ToList()
            };

            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointResults.FromBillingException(ex);
        }
    }

    private static SubscriptionPlanDto Map(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
    };
}