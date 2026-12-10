using System.Security.Claims;
using System.Threading;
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
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, MaxioBillingService service, CancellationToken ct) =>
            {
                return await HandleAsync(user, subscriptionId, request, service, ct);
            })
            .Produces<SubscriptionDto>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, int subscriptionId, SwitchPlanRequest request, MaxioBillingService service, CancellationToken ct)
    {
        var r = await service.SwitchAsync(user.UserName(), subscriptionId, request.PlanHandle, ct);
        return Results.Ok(r);
    }
}
