using System.Linq;
using System.Security.Claims;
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
/// Lists the calling user's subscriptions, read from Maxio (the billing system of record)
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsEndpoint.Query, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                return await HandleAsync(new Query(httpContext), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<ProblemDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Query query, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse(query.CorrelationId());

        var userName = query.HttpContext.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        try
        {
            var list = await billing.GetSubscriptionsAsync(userName, query.HttpContext.RequestAborted);
            response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
            response.IsComplete = list.IsComplete;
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
