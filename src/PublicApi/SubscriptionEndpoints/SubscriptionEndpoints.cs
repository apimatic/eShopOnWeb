using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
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

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>False when the plan list was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan; falls back to the configured default plan.</summary>
    public string? PlanHandle { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public CreateSubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Lists the subscription plans offered by the configured Maxio product family.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                var plans = await service.ListPlansAsync(ct);
                return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid())
                {
                    Plans = new List<PlanDto>(plans.Plans),
                    IsComplete = plans.IsComplete,
                });
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the authenticated user to a plan; a repeat returns the same subscription.</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, IMaxioSubscriptionService service,
                UserManager<ApplicationUser> users, ClaimsPrincipal principal, CancellationToken ct) =>
            {
                request ??= new CreateSubscriptionRequest();
                var user = await SubscriptionIdentity.ResolveAsync(principal, users, request.FirstName, request.LastName);
                var subscription = await service.SubscribeAsync(user, request.PlanHandle, ct);
                return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the authenticated user's subscriptions. Read-only: never creates a Maxio customer.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService service, UserManager<ApplicationUser> users,
                ClaimsPrincipal principal, CancellationToken ct) =>
            {
                var user = await SubscriptionIdentity.ResolveAsync(principal, users, null, null);
                var subs = await service.ListSubscriptionsAsync(user, ct);
                return Results.Ok(new MySubscriptionsResponse(Guid.NewGuid()) { Subscriptions = new List<SubscriptionDto>(subs) });
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
