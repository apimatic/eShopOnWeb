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
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint<IResult, SwitchPlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, MaxioBillingService service) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, MaxioBillingService service)
    {
        try
        {
            return Results.Ok(await service.SwitchPlanAsync(
                request.SubscriptionId, request.PlanHandle ?? request.Handle ?? request.Plan));
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}
