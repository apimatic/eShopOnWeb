using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly IMaxioSubscriptionService _subscriptionService;

    public SubscriptionPlansEndpoint(IMaxioSubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            (System.Func<HttpContext, Task<IResult>>)(async context => await HandleAsync(context)))
            .RequireAuthorization()
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithName("ListSubscriptionPlans")
            .WithDisplayName("List subscription plans");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        try
        {
            var plans = await _subscriptionService.GetPlansAsync(context.RequestAborted);
            var response = new SubscriptionPlansResponse();
            response.Plans.AddRange(plans.Select(SubscriptionPlanDto.FromModel));
            return Results.Ok(response);
        }
        catch (System.Exception ex) when (SubscriptionEndpointHelpers.IsKnownSubscriptionException(ex))
        {
            return SubscriptionEndpointHelpers.FromException(ex);
        }
    }
}
