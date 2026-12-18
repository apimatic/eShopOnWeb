using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using CorePlan = Microsoft.eShopWeb.ApplicationCore.Billing.SubscriptionPlanDto;
using CoreSubscription = Microsoft.eShopWeb.ApplicationCore.Billing.BillingSubscriptionDto;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (IMaxioBillingService service) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), service);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, IMaxioBillingService service)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());
        var plans = await service.GetPlansAsync();
        response.Plans = plans.Select(MapPlan).ToList();
        return Results.Ok(response);
    }

    private static SubscriptionPlanDto MapPlan(CorePlan plan)
    {
        return new SubscriptionPlanDto
        {
            ProductId = plan.ProductId,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequireCreditCard = plan.RequireCreditCard,
            DefaultPricePointHandle = plan.DefaultPricePointHandle,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents
        };
    }
}

public class ListSubscriptionPlansRequest : BaseRequest
{
}
