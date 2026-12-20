using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the billable plans from the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListEndpoint.ListSubscriptionPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptions, HttpContext httpContext) =>
            {
                var request = new ListSubscriptionPlansRequest { RequestAborted = httpContext.RequestAborted };
                return await HandleAsync(request, subscriptions);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionService subscriptions)
    {
        var response = new SubscriptionPlanListResponse(request.CorrelationId());

        try
        {
            var plans = await subscriptions.GetPlansAsync(request.RequestAborted);
            response.SubscriptionPlans.AddRange(plans.Select(SubscriptionPresentation.ToDto));
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionPresentation.FromException(exception);
        }
    }

    public class ListSubscriptionPlansRequest : BaseRequest
    {
        public CancellationToken RequestAborted { get; set; }
    }
}
