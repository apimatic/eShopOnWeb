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
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public record SubscribeRequest(ClaimsPrincipal User, string? PlanHandle, CancellationToken Ct);

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody body, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscribeRequest(user, body.PlanHandle, ct), svc);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest r, MaxioBillingService svc)
    {
        var s = await svc.SubscribeAsync(r.User, r.PlanHandle, r.Ct);
        return Results.Created($"api/subscriptions/{s.Id}", s);
    }
}
