using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans a shopper can subscribe to
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly ISubscriptionBillingService _billing;

    public ListSubscriptionPlansEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context) =>
            {
                return await HandleAsync(context);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var response = new ListSubscriptionPlansResponse();
        try
        {
            var catalog = await _billing.GetPlansAsync(context.RequestAborted);
            response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
            response.IsComplete = catalog.IsComplete;
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingResults.From(ex, context);
        }
    }
}
