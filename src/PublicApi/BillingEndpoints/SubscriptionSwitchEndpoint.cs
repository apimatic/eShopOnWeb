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
public record SwitchRequest(ClaimsPrincipal User, int Id, string? PlanHandle, CancellationToken Ct);

public class SubscriptionSwitchEndpoint : IEndpoint<IResult, SwitchRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchBody body, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchRequest(user, subscriptionId, body.PlanHandle, ct), svc);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchRequest r, MaxioBillingService svc)
    {
        return Results.Ok(await svc.SwitchAsync(r.User, r.Id, r.PlanHandle, r.Ct));
    }
}
