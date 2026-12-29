using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to.</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>True when the catalog was cut short at the page ceiling.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResultResponse : BaseResponse
{
    public SubscriptionResultResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}

/// <summary>Shared plumbing: identity from the JWT and the one mapping from failure to HTTP result.</summary>
internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    public static string? Reference(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IResult Error(int status, string message, Guid correlationId) =>
        Results.Json(new { statusCode = status, message, correlationId }, statusCode: status);

    public static async Task<IResult> Run(Guid correlationId, ILogger logger, Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (MaxioException ex)
        {
            return Error(ex.Status, ex.Message, correlationId);
        }
        catch (OperationCanceledException)
        {
            return Error(StatusCodes.Status499ClientClosedRequest, "Request canceled.", correlationId);
        }
    }
}

/// <summary>List the plans the shop offers (the configured Maxio product family).</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService service, ILogger<ListSubscriptionPlansEndpoint> logger, CancellationToken ct) =>
            {
                var id = Guid.NewGuid();
                return await SubscriptionEndpointSupport.Run(id, logger, async () =>
                {
                    var list = await service.ListPlansAsync(ct);
                    return Results.Ok(new ListPlansResponse(id) { Plans = list.Plans, Truncated = list.Truncated });
                });
            })
            .Produces<ListPlansResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Subscribe the caller to a plan (idempotent).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, IMaxioSubscriptionService service, ILogger<SubscribeEndpoint> logger, CancellationToken ct) =>
            {
                var id = request.CorrelationId();
                var reference = SubscriptionEndpointSupport.Reference(user);
                if (reference is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return SubscriptionEndpointSupport.Error(400, "planHandle is required.", id);
                return await SubscriptionEndpointSupport.Run(id, logger, async () =>
                {
                    var sub = await service.SubscribeAsync(reference, request.PlanHandle, ct);
                    return Results.Ok(new SubscriptionResultResponse(id) { Subscription = sub });
                });
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>The caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionService service, ILogger<MySubscriptionsEndpoint> logger, CancellationToken ct) =>
            {
                var id = Guid.NewGuid();
                var reference = SubscriptionEndpointSupport.Reference(user);
                if (reference is null) return Results.Unauthorized();
                return await SubscriptionEndpointSupport.Run(id, logger, async () =>
                    Results.Ok(new MySubscriptionsResponse(id) { Subscriptions = await service.ListMineAsync(reference, ct) }));
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Move one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, IMaxioSubscriptionService service, ILogger<SwitchSubscriptionEndpoint> logger, CancellationToken ct) =>
            {
                var id = request.CorrelationId();
                var reference = SubscriptionEndpointSupport.Reference(user);
                if (reference is null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return SubscriptionEndpointSupport.Error(400, "planHandle is required.", id);
                return await SubscriptionEndpointSupport.Run(id, logger, async () =>
                {
                    var sub = await service.SwitchAsync(reference, subscriptionId, request.PlanHandle, ct);
                    return Results.Ok(new SubscriptionResultResponse(id) { Subscription = sub });
                });
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}

/// <summary>Cancel one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IMaxioSubscriptionService service, ILogger<CancelSubscriptionEndpoint> logger, CancellationToken ct) =>
            {
                var id = Guid.NewGuid();
                var reference = SubscriptionEndpointSupport.Reference(user);
                if (reference is null) return Results.Unauthorized();
                return await SubscriptionEndpointSupport.Run(id, logger, async () =>
                    Results.Ok(new SubscriptionResultResponse(id) { Subscription = await service.CancelAsync(reference, subscriptionId, ct) }));
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }
}
