using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Shopper-facing billing endpoints: plans, subscribe, view, pause/resume, cancel/restart, switch, usage.
/// The caller is the JWT name claim; a subscription is theirs when its Maxio customer reference equals it.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const int MaxPlanPages = 50;
    private const int PageSize = 200;
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] (MaxioGateway g, HttpContext ctx) => ListPlans(g, ctx.RequestAborted))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] async (PlanHandleRequest request, ClaimsPrincipal user, MaxioSubscribeService svc, HttpContext ctx) =>
            {
                var caller = MaxioGateway.CallerOf(user);
                if (caller == null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                    return MaxioGateway.Error(400, "planHandle is required.");
                return await svc.SubscribeAsync(caller, request.PlanHandle.Trim(), ctx.RequestAborted);
            })
            .WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
                Owned(user, g, ctx, "read-subscription", subscriptionId, write: false, async (sub, ct) =>
                    Dto(sub)))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
                Owned(user, g, ctx, "pause", subscriptionId, write: true, async (sub, ct) =>
                {
                    var r = await g.Client.SubscriptionStatus.PauseSubscription(
                        new PauseSubscriptionRequest { SubscriptionId = subscriptionId }, g.Opts(true), ct);
                    return Dto(r.Subscription);
                }, s => s.State == SubscriptionState.OnHold))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
                Owned(user, g, ctx, "resume", subscriptionId, write: true, async (sub, ct) =>
                {
                    var r = await g.Client.SubscriptionStatus.ResumeSubscription(
                        new ResumeSubscriptionRequest { SubscriptionId = subscriptionId }, g.Opts(true), ct);
                    return Dto(r.Subscription);
                }, s => s.State != SubscriptionState.OnHold))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
                Owned(user, g, ctx, "cancel", subscriptionId, write: true, async (sub, ct) =>
                {
                    var r = await g.Client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, g.Opts(true), ct);
                    return Dto(r.Subscription);
                }, s => s.State == SubscriptionState.Canceled))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
                Owned(user, g, ctx, "restart", subscriptionId, write: true, async (sub, ct) =>
                {
                    // PreserveBalance: a restart must not write off what the shopper owed at cancellation
                    var r = await g.Client.SubscriptionStatus.ReactivateSubscription(
                        new ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
                        }, g.Opts(true), ct);
                    return Dto(r.Subscription);
                }, s => s.State != SubscriptionState.Canceled))
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
            {
                if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                    return Task.FromResult(MaxioGateway.Error(400, "planHandle is required."));
                var handle = request.PlanHandle.Trim();
                return Owned(user, g, ctx, "switch", subscriptionId, write: true, async (sub, ct) =>
                {
                    var r = await g.Client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = handle }
                            }
                        }, g.Opts(true), ct);
                    // the shopper must end up on the new plan: never report success otherwise
                    if (r.Subscription?.Product?.Handle != handle)
                        return MaxioGateway.Error(422, "The subscription was not moved to the requested plan.");
                    return Dto(r.Subscription);
                }, s => s.Product?.Handle == handle);
            })
            .WithTags("SubscriptionEndpoints");

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, string? date, ClaimsPrincipal user, MaxioGateway g, HttpContext ctx) =>
            {
                if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    return Task.FromResult(MaxioGateway.Error(400, "date is required as YYYY-MM-DD."));
                return Owned(user, g, ctx, "usage", subscriptionId, write: false, (sub, ct) => Usage(g, subscriptionId, day, ct));
            })
            .WithTags("SubscriptionEndpoints");
    }

    private static IResult Dto(Subscription? sub)
    {
        if (sub == null) return MaxioGateway.Error(502, "The billing provider returned no subscription.");
        var dto = SubscriptionDto.From(sub);
        return dto == null
            ? MaxioGateway.Error(502, "The billing provider did not report a balance.")
            : Results.Ok(dto);
    }

    /// <summary>Ownership check (identity from the JWT), then the action; everything else is judged by Maxio.</summary>
    private static async Task<IResult> Owned(ClaimsPrincipal user, MaxioGateway g, HttpContext ctx, string op, int subscriptionId,
        bool write, Func<Subscription, CancellationToken, Task<IResult>> action, Func<Subscription, bool>? landed = null)
    {
        var caller = MaxioGateway.CallerOf(user);
        if (caller == null) return Results.Unauthorized();

        return await g.RunAsync(op, ctx.RequestAborted, async ct =>
        {
            var sub = await g.ReadOwnedAsync(subscriptionId, caller, ct);
            if (sub == null) return MaxioGateway.NotFound();
            return await action(sub, ct);
        },
        landed == null ? null : async ct =>
        {
            // the write may have landed: re-read what Maxio holds and settle from it
            var sub = await g.ReadOwnedAsync(subscriptionId, caller, ct);
            return sub != null && landed(sub) ? Dto(sub) : null;
        });
    }

    private async Task<IResult> ListPlans(MaxioGateway g, CancellationToken requestAborted)
    {
        return await g.RunAsync("list-plans", requestAborted, async ct =>
        {
            var plans = new List<PlanDto>();
            var truncated = false;
            for (var page = 1; ; page++)
            {
                if (page > MaxPlanPages) { truncated = true; break; }
                var items = await g.Client.Products.ListProducts(
                    new ListProductsRequest { Page = page, PerPage = PageSize }, g.Opts(false), ct);
                plans.AddRange(items.Where(i => i.Product != null).Select(i => PlanDto.From(i.Product!)));
                if (items.Count < PageSize) break;
            }
            return Results.Ok(new { plans, truncated });
        });
    }

    private static async Task<IResult> Usage(MaxioGateway g, int subscriptionId, DateOnly day, CancellationToken ct)
    {
        var comps = await g.Client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = subscriptionId }, g.Opts(false), ct);
        var metered = comps.Select(c => c.Component)
            .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent)
            .ToList();

        // the day is [date, date + 1): the provider's day boundary is the site's time zone
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var truncated = false;
        var result = new List<object>();
        foreach (var c in metered)
        {
            var entries = new List<object>();
            decimal total = 0;
            for (var page = 1; ; page++)
            {
                if (page > 50) { truncated = true; break; }
                var usages = await g.Client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = subscriptionId,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PageSize
                    }, g.Opts(false), ct);
                foreach (var u in usages.Select(x => x.Usage))
                {
                    decimal q = 0;
                    if (u.Quantity != null)
                    {
                        if (u.Quantity.TryGetInt(out var qi)) q = qi;
                        else if (u.Quantity.TryGetString(out var qs) && decimal.TryParse(qs, NumberStyles.Any, CultureInfo.InvariantCulture, out var qd)) q = qd;
                    }
                    total += q;
                    entries.Add(new { id = u.Id, quantity = q, overageQuantity = u.OverageQuantity, memo = u.Memo, createdAt = u.CreatedAt });
                }
                if (usages.Count < PageSize) break;
            }
            result.Add(new
            {
                componentId = c!.ComponentId,
                componentHandle = c.ComponentHandle,
                name = c.Name,
                unitName = c.UnitName,
                totalQuantity = total,
                entries
            });
        }
        return Results.Ok(new { subscriptionId, date = day.ToString("yyyy-MM-dd"), components = result, truncated });
    }
}
