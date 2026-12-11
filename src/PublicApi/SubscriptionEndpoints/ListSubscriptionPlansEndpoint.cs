using System;
using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans offered for the configured Maxio product family.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptions, HttpContext http) =>
            {
                var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
                try
                {
                    var result = await subscriptions.ListPlansAsync(http.RequestAborted);
                    response.IsComplete = result.IsComplete;
                    response.Plans = result.Plans.Select(p => new SubscriptionPlanDto
                    {
                        Handle = p.Handle,
                        Name = p.Name,
                        Description = p.Description,
                        Price = p.Price,
                        Interval = p.Interval,
                        IntervalUnit = p.IntervalUnit
                    }).ToList();
                    return Results.Ok(response);
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionEndpointSupport.ToResult(ex);
                }
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
