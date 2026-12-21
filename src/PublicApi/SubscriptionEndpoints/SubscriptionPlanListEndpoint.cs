using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly ISubscriptionBillingService _billingService;

    public SubscriptionPlanListEndpoint(ISubscriptionBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext context) =>
            {
                return await HandleAsync(context);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists subscription plans",
                Description = "Reads active plans from the configured Maxio product family.",
                OperationId = "subscriptions.listPlans",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var response = new ListSubscriptionPlansResponse();

        try
        {
            var plans = await _billingService.GetPlansAsync(context.RequestAborted);
            response.SubscriptionPlans.AddRange(plans.Select(SubscriptionPlanDto.From));
            return Results.Ok(response);
        }
        catch (System.Exception ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
    }
}
