using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// A signed-in shopper subscribes to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, UserManager<ApplicationUser> users, CancellationToken ct) =>
                await HandleAsync(request, user, billing, users, ct))
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, BillingService billing, UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var identity = Caller.Identity(user);
        var email = (await users.FindByNameAsync(identity))?.Email ?? identity;
        var sub = await billing.Subscribe(identity, email, request.PlanHandle, ct);
        var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = sub };
        return Results.Created($"api/subscriptions/{sub.Id}", response);
    }
}
