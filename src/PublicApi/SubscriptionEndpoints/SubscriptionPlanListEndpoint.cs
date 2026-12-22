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
/// Lists the subscription plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(subscriptionBillingService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .RequireAuthorization()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new ListSubscriptionPlansResponse();

        try
        {
            var plans = await subscriptionBillingService.GetPlansAsync();
            response.Plans.AddRange(plans.Select(p => new SubscriptionPlanDto
            {
                Handle = p.Handle,
                Name = p.Name,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                InitialChargeInCents = p.InitialChargeInCents,
                TrialPriceInCents = p.TrialPriceInCents,
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialIntervalUnit,
                RequireCreditCard = p.RequireCreditCard,
                Taxable = p.Taxable,
            }));

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
    }
}