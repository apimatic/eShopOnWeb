using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
    public string? NewPlanHandle { get => null; set => PlanHandle ??= value; }
    public string? ProductHandle { get => null; set => PlanHandle ??= value; }
    public string? Handle { get => null; set => PlanHandle ??= value; }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, SwitchPlanRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionBillingService billing, CancellationToken ct)
                => await HandleAsync(subscriptionId, request ?? new SwitchPlanRequest(), user, users, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(string subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> users, ISubscriptionBillingService billing, CancellationToken ct)
    {
        if (!long.TryParse(subscriptionId, out var id))
        {
            return Results.BadRequest(new { statusCode = 400, message = "subscriptionId must be numeric." });
        }
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { statusCode = 400, message = "A plan handle is required." });
        }

        var caller = await SubscriptionCaller.ResolveAsync(user, users);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await billing.SwitchPlanAsync(caller, id, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(subscription) });
    }
}
