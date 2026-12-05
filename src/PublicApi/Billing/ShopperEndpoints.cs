using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }

    /// <summary>Accepted as an alias of <see cref="PlanHandle"/>.</summary>
    public string? Handle { get; set; }

    public string? Resolve() => string.IsNullOrWhiteSpace(PlanHandle) ? Handle : PlanHandle;
}

public class ListPlansResponse : BaseResponse
{
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = System.Array.Empty<PlanDto>();
    public bool Truncated { get; set; }
}

internal static class ShopperAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT; a token without a name cannot own subscriptions.</summary>
    public static string Username(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (PlanCatalog catalog, CancellationToken ct) =>
                {
                    var offered = await catalog.GetOfferedAsync(ct);
                    return Results.Ok(new ListPlansResponse { Plans = offered.Plans, Truncated = offered.Truncated });
                })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (PlanHandleRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                {
                    var created = await service.SubscribeAsync(ShopperAuth.Username(user), request.Resolve(), ct);
                    return Results.Created($"api/subscriptions/{created.Id}", created);
                })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's own subscriptions, including whether anything is owed.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.GetAsync(ShopperAuth.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart one of the shopper's subscriptions.</summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.PauseAsync(ShopperAuth.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.ResumeAsync(ShopperAuth.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.CancelAsync(ShopperAuth.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.RestartAsync(ShopperAuth.Username(user), subscriptionId, ct)))
            .Produces<SubscriptionDto>().WithTags("BillingEndpoints");
    }
}

/// <summary>Switches one of the shopper's subscriptions to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.SwitchAsync(ShopperAuth.Username(user), subscriptionId, request.Resolve(), ct)))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the metered usage of one of the shopper's subscriptions on a single day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = ShopperAuth.Scheme)] async (int subscriptionId, string? date, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                    Results.Ok(await service.GetUsageAsync(ShopperAuth.Username(user), subscriptionId, date, ct)))
            .Produces<UsageDayDto>()
            .WithTags("BillingEndpoints");
    }
}
