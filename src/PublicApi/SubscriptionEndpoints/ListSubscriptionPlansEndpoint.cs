using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the plans offered by the configured Maxio product family
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService subscriptions, CancellationToken ct) =>
            {
                var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
                try
                {
                    var plans = await subscriptions.ListPlans(ct);
                    response.Plans = plans.Plans.Select(p => new PlanDto
                    {
                        Handle = p.Handle, Name = p.Name, PriceInCents = p.PriceInCents,
                        Interval = p.Interval, IntervalUnit = p.IntervalUnit,
                    }).ToList();
                    response.Truncated = plans.Truncated;
                    return Results.Ok(response);
                }
                catch (MaxioException ex)
                {
                    return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
                }
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
