using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Shopper-facing subscription endpoints. The caller identity comes from the JWT.</summary>
public class ShopperBillingEndpoints : IEndpoint
{
    private const string TAG = "BillingEndpoints";
    private const string JWT = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JWT)] (HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () => Results.Ok(await svc.ListPlans(http.RequestAborted))))
            .Produces<PlanListResponse>().WithTags(TAG);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JWT)] (SubscribeRequest request, HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () =>
                {
                    var user = BillingEndpointSupport.Username(http.User);
                    if (user is null) return BillingEndpointSupport.NeedUser();
                    var dto = await svc.Subscribe(user, request?.PlanHandle, http.RequestAborted);
                    return Results.Created($"api/subscriptions/{dto.Id}", dto);
                }))
            .Produces<SubscriptionDto>(201).WithTags(TAG);

        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.GetSubscription(user, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.Pause(user, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.Resume(user, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.Cancel(user, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.Restart(user, subscriptionId, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, MaxioBillingService svc) =>
                Owned(http, user => svc.Switch(user, subscriptionId, request?.PlanHandle, http.RequestAborted)))
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JWT)] (int subscriptionId, string? date, HttpContext http, MaxioBillingService svc) =>
                BillingEndpointSupport.RunAsync(http, async () =>
                {
                    var user = BillingEndpointSupport.Username(http.User);
                    if (user is null) return BillingEndpointSupport.NeedUser();
                    if (!BillingEndpointSupport.TryParseDate(date, out var day))
                        return BillingEndpointSupport.Error(400, "date is required, as YYYY-MM-DD.");
                    return Results.Ok(await svc.Usage(user, subscriptionId, day, http.RequestAborted));
                }))
            .Produces<UsageResponseDto>().WithTags(TAG);
    }

    private static Task<IResult> Owned<T>(HttpContext http, Func<string, Task<T>> action) =>
        BillingEndpointSupport.RunAsync(http, async () =>
        {
            var user = BillingEndpointSupport.Username(http.User);
            if (user is null) return BillingEndpointSupport.NeedUser();
            return Results.Ok(await action(user));
        });
}
