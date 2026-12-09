using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>Shopper endpoints for plans and subscriptions. Identity comes from the JWT.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Tag = "SubscriptionEndpoints";
    private const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    private static Task<IResult> ForShopper(HttpContext http, Func<string, Task<IResult>> handler) =>
        MaxioEndpointSupport.Execute(() =>
        {
            var name = MaxioEndpointSupport.UserName(http.User);
            return string.IsNullOrWhiteSpace(name)
                ? Task.FromResult(MaxioEndpointSupport.Refuse(401, "The token carries no user name."))
                : handler(name);
        });

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Scheme)] (MaxioService maxio, CancellationToken ct) =>
                MaxioEndpointSupport.Execute(async () => Results.Ok(await maxio.ListPlans(ct))))
            .Produces<PlanListDto>().WithTags("PlanEndpoints");

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Scheme)] (SubscribeRequest request, HttpContext http, MaxioService maxio,
                UserManager<ApplicationUser> users, CancellationToken ct) =>
                ForShopper(http, async name =>
                {
                    var user = await users.FindByNameAsync(name);
                    var email = user?.Email ?? (name.Contains('@') ? name : null);
                    var sub = await maxio.Subscribe(name, email, request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
            .Produces<SubscriptionDto>(201).WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.GetSubscription(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.Pause(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.Resume(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.Cancel(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.Restart(name, subscriptionId, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, SwitchPlanRequest request, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name => Results.Ok(await maxio.Switch(name, subscriptionId, request?.PlanHandle, ct))))
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Scheme)] (int subscriptionId, string? date, HttpContext http, MaxioService maxio, CancellationToken ct) =>
                ForShopper(http, async name =>
                {
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                        return MaxioEndpointSupport.Refuse(400, "Query parameter 'date' must be a calendar date, YYYY-MM-DD.");
                    return Results.Ok(await maxio.UsageForDay(name, subscriptionId, day, ct));
                }))
            .Produces<UsageDayDto>().WithTags(Tag);
    }
}
