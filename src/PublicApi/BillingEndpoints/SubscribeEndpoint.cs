using System;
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

public record SubscribeRequest(string? PlanHandle);

/// <summary>
/// Subscribes the signed-in shopper to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await HandleAsync(request, user, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
        BillingEndpointSupport.Run(async () =>
        {
            var sub = await billing.SubscribeAsync(BillingEndpointSupport.UserName(user), request?.PlanHandle, ct);
            return Results.Created($"api/subscriptions/{sub.Id}", sub);
        });
}
