using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanHandleRequest(string? PlanHandle);

/// <summary>Shopper-facing subscription endpoints. Identity comes from the JWT.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans", [Authorize(AuthenticationSchemes = Scheme)] (MaxioGateway g, CancellationToken ct) =>
                BillingEndpointSupport.Run(async () => await g.ListPlans(ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions", [Authorize(AuthenticationSchemes = Scheme)] (PlanHandleRequest body, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Subscribe(user, body.PlanHandle ?? "", ct), 201))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Get(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Pause(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Resume(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Cancel(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Restart(user, subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, PlanHandleRequest body, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Switch(user, subscriptionId, body.PlanHandle ?? "", ct)))
            .WithTags("BillingEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage", [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, string? date, HttpContext ctx, MaxioGateway g, CancellationToken ct) =>
                Owned(ctx, user => g.Usage(user, subscriptionId, date, ct)))
            .WithTags("BillingEndpoints");
    }

    private static Task<IResult> Owned<T>(HttpContext ctx, System.Func<string, Task<T>> handler, int status = 200) =>
        BillingEndpointSupport.UserName(ctx) is { Length: > 0 } user
            ? BillingEndpointSupport.Run(() => handler(user), status)
            : Task.FromResult(BillingEndpointSupport.Unauthorized());
}
