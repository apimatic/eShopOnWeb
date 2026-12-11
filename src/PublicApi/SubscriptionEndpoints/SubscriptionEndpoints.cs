using System;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static IResult Fail(BillingException ex) =>
        Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
}

/// <summary>Lists the plans of the configured Maxio product family</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(service, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        try
        {
            var listing = await service.ListPlansAsync(ct);
            return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid())
            {
                Plans = listing.Plans.ToList(),
                Truncated = listing.Truncated
            });
        }
        catch (BillingException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}

/// <summary>Subscribes the authenticated user to a plan</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request, user.Identity?.Name, service, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, null, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, string? userName,
        ISubscriptionService service, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
        try
        {
            var sub = await service.SubscribeAsync(userName, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (BillingException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}

/// <summary>Lists the authenticated user's subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(user.Identity?.Name, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(null, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(string? userName, ISubscriptionService service, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
        try
        {
            var subs = await service.ListMySubscriptionsAsync(userName, ct);
            return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid()) { Subscriptions = subs.ToList() });
        }
        catch (BillingException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}
