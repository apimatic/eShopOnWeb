using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

// Request bodies

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class SetNextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}

// Shopper endpoints: any signed-in JWT; the shopper is the JWT's name claim.

/// <summary>Lists the plans a shopper can subscribe to</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBilling billing, CancellationToken ct) =>
            {
                var response = new ListPlansResponse(new ListPlansRequestId().CorrelationId());
                var (plans, truncated) = await billing.ListPlansAsync(ct);
                response.Plans.AddRange(plans);
                response.Truncated = truncated;
                return Results.Ok(response);
            })
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }

    private sealed class ListPlansRequestId : BaseRequest { }
}

/// <summary>Subscribes the signed-in shopper to a plan (no card details)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.SubscribeAsync(user.Identity?.Name, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether anything is owed</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var sub = await billing.GetSubscriptionAsync(user.Identity?.Name, subscriptionId, ct);
                return Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = sub });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pauses a subscription</summary>
public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = await billing.PauseAsync(user.Identity?.Name, subscriptionId, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Resumes a paused subscription</summary>
public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = await billing.ResumeAsync(user.Identity?.Name, subscriptionId, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Cancels a subscription</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = await billing.CancelAsync(user.Identity?.Name, subscriptionId, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Restarts a cancelled subscription</summary>
public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(System.Guid.NewGuid()) { Subscription = await billing.RestartAsync(user.Identity?.Name, subscriptionId, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription to another plan</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = await billing.SwitchAsync(user.Identity?.Name, subscriptionId, request.PlanHandle, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows the metered usage of a subscription on one day</summary>
public class GetUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBilling billing, CancellationToken ct) =>
            {
                var (usage, truncated) = await billing.GetUsageAsync(user.Identity?.Name, subscriptionId, date, ct);
                var response = new UsageResponse(System.Guid.NewGuid()) { Date = date ?? string.Empty, Truncated = truncated };
                response.Usage.AddRange(usage);
                return Results.Ok(response);
            })
            .Produces<UsageResponse>()
            .WithTags("BillingEndpoints");
    }
}

// Staff endpoints: the administrator role the project already uses.

/// <summary>Adds a plan (name, monthly price, brand) to the billing system</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, IReadRepository<CatalogBrand> brands, MaxioBilling billing, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                    throw new BillingException(400, "name is required.");
                if (string.IsNullOrWhiteSpace(request.Brand))
                    throw new BillingException(400, "brand is required.");

                // each plan belongs to a brand in the shop's catalog: checked before any billing call
                var catalogBrand = (await brands.ListAsync(ct))
                    .FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), System.StringComparison.OrdinalIgnoreCase));
                if (catalogBrand is null)
                    throw new BillingException(400, $"Brand '{request.Brand}' is not in the catalog.");

                var plan = await billing.AddPlanAsync(request.Name.Trim(), request.MonthlyPrice, catalogBrand.Brand, ct);
                return Results.Created($"api/admin/plans/{plan.Id}", new PlanResponse(request.CorrelationId()) { Plan = plan });
            })
            .Produces<PlanResponse>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Prices a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new CurrencyPriceResponse(request.CorrelationId()) { CurrencyPrice = await billing.SetCurrencyPriceAsync(planId, request.Currency, request.Price, ct) }))
            .Produces<CurrencyPriceResponse>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
                Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = await billing.SetNextBillingDateAsync(subscriptionId, request.Date, ct) }))
            .Produces<SubscriptionResponse>()
            .WithTags("BillingEndpoints");
    }
}
