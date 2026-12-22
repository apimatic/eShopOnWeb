using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available for subscription (Maxio product family).
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioBillingService maxioBillingService) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), maxioBillingService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, IMaxioBillingService maxioBillingService)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());

        var plans = await maxioBillingService.GetPlansAsync();
        response.SubscriptionPlans.AddRange(plans.Select(plan => new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            InitialChargeInCents = plan.InitialChargeInCents,
            TrialPriceInCents = plan.TrialPriceInCents,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit
        }));

        return Results.Ok(response);
    }
}