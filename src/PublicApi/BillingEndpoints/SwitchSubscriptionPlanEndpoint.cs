using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Switches a subscription to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, int, PlanHandleRequest, MaxioBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest request, MaxioBilling b) =>
            {
                return await HandleAsync(subscriptionId, request, b);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, PlanHandleRequest request, MaxioBilling b) =>
        b.RunAsync(async () =>
        {
            var result = await b.SwitchAsync(subscriptionId, request.PlanHandle);
            return Results.Ok(result);
        });
}
