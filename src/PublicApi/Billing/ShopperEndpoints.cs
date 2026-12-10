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

/// <summary>The caller's identity comes from the JWT, never from the request.</summary>
internal static class Caller
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string Name(ClaimsPrincipal user) => user.Identity?.Name
        ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new BillingException(401, "The token carries no user name.");
}

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class ListPlansEndpoint : IEndpoint<IResult, CancellationToken, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(ct, billing))
            .Produces<PlanListResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, MaxioBillingService billing) =>
        Results.Ok(await billing.ListPlansAsync(ct));
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, Call<SubscribeRequest>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (SubscribeRequest request, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<SubscribeRequest>(Caller.Name(user), request, ct), billing))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<SubscribeRequest> call, MaxioBillingService billing)
    {
        var sub = await billing.SubscribeAsync(call.Caller, call.Input.PlanHandle, call.Ct);
        return Results.Created($"api/subscriptions/{sub.Id}", sub);
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether they owe anything on it.</summary>
public class GetSubscriptionEndpoint : IEndpoint<IResult, Call<int>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<int>(Caller.Name(user), subscriptionId, ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<int> call, MaxioBillingService billing) =>
        Results.Ok(await billing.GetAsync(call.Caller, call.Input, call.Ct));
}

/// <summary>Pauses a subscription.</summary>
public class PauseSubscriptionEndpoint : IEndpoint<IResult, Call<int>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<int>(Caller.Name(user), subscriptionId, ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<int> call, MaxioBillingService billing) =>
        Results.Ok(await billing.PauseAsync(call.Caller, call.Input, call.Ct));
}

/// <summary>Resumes a paused subscription.</summary>
public class ResumeSubscriptionEndpoint : IEndpoint<IResult, Call<int>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<int>(Caller.Name(user), subscriptionId, ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<int> call, MaxioBillingService billing) =>
        Results.Ok(await billing.ResumeAsync(call.Caller, call.Input, call.Ct));
}

/// <summary>Cancels a subscription.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, Call<int>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<int>(Caller.Name(user), subscriptionId, ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<int> call, MaxioBillingService billing) =>
        Results.Ok(await billing.CancelAsync(call.Caller, call.Input, call.Ct));
}

/// <summary>Restarts a cancelled subscription.</summary>
public class RestartSubscriptionEndpoint : IEndpoint<IResult, Call<int>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<int>(Caller.Name(user), subscriptionId, ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<int> call, MaxioBillingService billing) =>
        Results.Ok(await billing.RestartAsync(call.Caller, call.Input, call.Ct));
}

public sealed record SwitchCall(int SubscriptionId, string? PlanHandle);

/// <summary>Switches a subscription (cancelled ones included) to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, Call<SwitchCall>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<SwitchCall>(Caller.Name(user), new SwitchCall(subscriptionId, request.PlanHandle), ct), billing))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<SwitchCall> call, MaxioBillingService billing) =>
        Results.Ok(await billing.SwitchAsync(call.Caller, call.Input.SubscriptionId, call.Input.PlanHandle, call.Ct));
}

public sealed record UsageCall(int SubscriptionId, string? Date);

/// <summary>Shows the metered usage of a subscription on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, Call<UsageCall>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, string? date, ClaimsPrincipal user, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<UsageCall>(Caller.Name(user), new UsageCall(subscriptionId, date), ct), billing))
            .Produces<DailyUsageResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<UsageCall> call, MaxioBillingService billing) =>
        Results.Ok(await billing.UsageAsync(call.Caller, call.Input.SubscriptionId, call.Input.Date, call.Ct));
}
