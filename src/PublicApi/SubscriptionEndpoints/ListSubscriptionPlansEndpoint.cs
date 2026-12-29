using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans the configured Maxio product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService service, HttpContext http) => await HandleAsync(service, http))
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionService service, HttpContext http) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var response = new ListPlansResponse(Guid.NewGuid());
            var plans = await service.ListPlansAsync(http.RequestAborted);
            response.Plans = new(plans.Plans);
            response.Truncated = plans.Truncated;
            return Results.Ok(response);
        });
}
