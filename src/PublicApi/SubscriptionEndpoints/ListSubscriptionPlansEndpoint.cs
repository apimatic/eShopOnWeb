using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer (read from Maxio, the billing system of record)
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansEndpoint.Query, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                return await HandleAsync(new Query(httpContext), billing);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<ProblemDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Query query, ISubscriptionBillingService billing)
    {
        var response = new ListSubscriptionPlansResponse(query.CorrelationId());
        try
        {
            var catalog = await billing.GetPlansAsync(query.HttpContext.RequestAborted);
            response.Plans.AddRange(catalog.Plans.Select(SubscriptionPlanDto.From));
            response.IsComplete = catalog.IsComplete;
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingProblem.From(ex, query.HttpContext);
        }
    }

    public sealed class Query : BaseRequest
    {
        public Query(HttpContext httpContext) => HttpContext = httpContext;

        public HttpContext HttpContext { get; }
    }
}
