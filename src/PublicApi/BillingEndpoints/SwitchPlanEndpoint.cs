using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Switches one of the caller's subscriptions to another plan
/// </summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, int, SwitchPlanRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, HttpContext http) =>
            {
                return await HandleAsync(subscriptionId, request, http);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, HttpContext http)
    {
        var billing = http.RequestServices.GetRequiredService<MaxioBillingService>();
        var user = BillingHttp.Username(http);
        return Results.Ok(await billing.BoundedAsync(ct => billing.SwitchAsync(subscriptionId, user, request.PlanHandle, ct), http.RequestAborted));
    }
}
