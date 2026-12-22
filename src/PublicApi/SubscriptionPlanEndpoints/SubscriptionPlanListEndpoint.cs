using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// Lists the subscription plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioBillingService maxioBillingService) =>
            {
                return await HandleAsync(maxioBillingService);
            })
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioBillingService maxioBillingService)
    {
        var response = new ListSubscriptionPlansResponse(Guid.NewGuid());

        var plans = await maxioBillingService.GetSubscriptionPlansAsync();

        response.SubscriptionPlans.AddRange(plans.Select(plan => new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            FormattedPrice = FormatPrice(plan.PriceInCents),
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable
        }));

        return Results.Ok(response);
    }

    private static string FormatPrice(long priceInCents) =>
        (priceInCents / 100m).ToString("C", CultureInfo.GetCultureInfo("en-US"));
}