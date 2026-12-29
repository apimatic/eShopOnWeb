using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans (Maxio products) this shop offers.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBilling billing, CancellationToken ct) =>
            {
                try
                {
                    var plans = await billing.ListPlansAsync(ct);
                    return Results.Ok(new SubscriptionPlansResponse(new BaseRequestStub().CorrelationId())
                    { Plans = plans.Plans, Truncated = plans.Truncated });
                }
                catch (BillingException ex) { return BillingEndpointSupport.Failure(ex); }
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the caller to a plan (idempotent per plan).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequestBody? body, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                ISubscriptionBilling billing, CancellationToken ct) =>
            {
                var caller = await BillingEndpointSupport.ResolveCaller(user, users);
                if (caller is null) return BillingEndpointSupport.Unauthorized();
                var handle = body?.Resolve();
                if (handle is null)
                    return Results.BadRequest(new { statusCode = 400, message = "planHandle is required." });
                try
                {
                    var sub = await billing.SubscribeAsync(caller, handle, ct);
                    return Results.Ok(new SubscriptionResponse(new BaseRequestStub().CorrelationId(), sub));
                }
                catch (BillingException ex) { return BillingEndpointSupport.Failure(ex); }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>The caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken ct) =>
            {
                var caller = await BillingEndpointSupport.ResolveCaller(user, users);
                if (caller is null) return BillingEndpointSupport.Unauthorized();
                try
                {
                    var subs = await billing.ListSubscriptionsAsync(caller, ct);
                    return Results.Ok(new MySubscriptionsResponse(new BaseRequestStub().CorrelationId()) { Subscriptions = subs });
                }
                catch (BillingException ex) { return BillingEndpointSupport.Failure(ex); }
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SubscribeRequestBody? body, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                ISubscriptionBilling billing, CancellationToken ct) =>
            {
                var caller = await BillingEndpointSupport.ResolveCaller(user, users);
                if (caller is null) return BillingEndpointSupport.Unauthorized();
                var handle = body?.Resolve();
                if (handle is null)
                    return Results.BadRequest(new { statusCode = 400, message = "planHandle is required." });
                try
                {
                    var sub = await billing.SwitchPlanAsync(caller, subscriptionId, handle, ct);
                    return Results.Ok(new SubscriptionResponse(new BaseRequestStub().CorrelationId(), sub));
                }
                catch (BillingException ex) { return BillingEndpointSupport.Failure(ex); }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, UserManager<ApplicationUser> users,
                ISubscriptionBilling billing, CancellationToken ct) =>
            {
                var caller = await BillingEndpointSupport.ResolveCaller(user, users);
                if (caller is null) return BillingEndpointSupport.Unauthorized();
                try
                {
                    var sub = await billing.CancelAsync(caller, subscriptionId, ct);
                    return Results.Ok(new SubscriptionResponse(new BaseRequestStub().CorrelationId(), sub));
                }
                catch (BillingException ex) { return BillingEndpointSupport.Failure(ex); }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

internal class BaseRequestStub : BaseRequest { }
