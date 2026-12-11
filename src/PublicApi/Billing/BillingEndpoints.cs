using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Shopper-facing and staff-facing subscription billing routes. The caller is always the JWT's user name;
/// staff routes need the administrator role the project already uses.
/// </summary>
public class BillingEndpoints : IEndpoint
{
    private const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    private static string UserName(ClaimsPrincipal principal) => principal.Identity?.Name ?? string.Empty;

    private static SubscriptionInfoResponse Wrap(SubscriptionDto dto) => new() { Subscription = dto };

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // 1. plans
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] async (BillingService billing, CancellationToken ct) =>
                Results.Ok(new ListPlansResponse { Plans = await billing.ListPlans(ct) }))
            .Produces<ListPlansResponse>().WithTags("BillingEndpoints");

        // 2. subscribe
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] async (SubscribeRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
            {
                var (sub, created) = await billing.Subscribe(UserName(user), request.PlanHandle, ct);
                var body = Wrap(sub);
                return created ? Results.Created($"api/subscriptions/{sub.SubscriptionId}", body) : Results.Ok(body);
            })
            .Produces<SubscriptionInfoResponse>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        // 3. subscription page
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Get(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");

        // 4. pause / resume
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Pause(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Resume(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");

        // 5. cancel / restart
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Cancel(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Restart(UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");

        // 6. switch plan
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.Switch(UserName(user), subscriptionId, request.PlanHandle, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");

        // 7. usage for a day
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JWT)] async (int subscriptionId, string? date, ClaimsPrincipal user, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.UsageForDay(UserName(user), subscriptionId, date, ct)))
            .Produces<DayUsageResponse>().WithTags("BillingEndpoints");

        // 8. staff: new plan
        app.MapPost("api/admin/plans",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (CreatePlanRequest request, BillingService billing, CancellationToken ct) =>
            {
                var plan = await billing.CreatePlan(request, ct);
                return Results.Created($"api/plans", new PlanInfoResponse { Plan = plan });
            })
            .Produces<PlanInfoResponse>(StatusCodes.Status201Created).WithTags("BillingEndpoints");

        // 9. staff: price in another currency
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int planId, CurrencyPriceRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(await billing.SetCurrencyPrice(planId, request, ct)))
            .Produces<CurrencyPriceResponse>().WithTags("BillingEndpoints");

        // 10. staff: next billing date
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = ADMIN, AuthenticationSchemes = JWT)] async (int subscriptionId, NextBillingDateRequest request, BillingService billing, CancellationToken ct) =>
                Results.Ok(Wrap(await billing.SetNextBillingDate(subscriptionId, request.Date, ct))))
            .Produces<SubscriptionInfoResponse>().WithTags("BillingEndpoints");
    }
}
