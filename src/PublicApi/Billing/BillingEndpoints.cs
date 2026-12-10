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

/// <summary>Shared by every billing endpoint: the caller comes from the JWT, failures become a 4xx with a reason.</summary>
public static class BillingEndpointHelpers
{
    public static string? CallerName(ClaimsPrincipal user) => user.Identity?.Name;

    public static async Task<IResult> Respond<T>(System.Func<Task<T>> action, bool created = false, string? location = null)
    {
        try
        {
            var result = await action();
            return created ? Results.Created(location ?? string.Empty, result) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Unauthenticated() =>
        Results.Json(new { statusCode = 401, message = "The token carries no user name." }, statusCode: 401);
}

public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BillingService service, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Respond(() => service.ListPlansAsync(ct));
            })
            .Produces<ListPlansResponse>()
            .WithTags("PlanEndpoints");
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.SubscribeAsync(name, request.PlanHandle, ct), created: true, location: "api/subscriptions");
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.GetSubscriptionAsync(name, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class PauseSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.PauseAsync(name, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.ResumeAsync(name, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.CancelAsync(name, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.RestartAsync(name, subscriptionId, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.SwitchPlanAsync(name, subscriptionId, request.PlanHandle, ct));
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, BillingService service, ClaimsPrincipal user, CancellationToken ct) =>
            {
                var name = BillingEndpointHelpers.CallerName(user);
                if (string.IsNullOrEmpty(name)) return BillingEndpointHelpers.Unauthenticated();
                return await BillingEndpointHelpers.Respond(() => service.UsageForDayAsync(name, subscriptionId, date, ct));
            })
            .Produces<UsageResponseDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, BillingService service, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Respond(() => service.CreatePlanAsync(request, ct), created: true, location: "api/plans");
            })
            .Produces<PlanDto>()
            .WithTags("AdminBillingEndpoints");
    }
}

public class AddCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, BillingService service, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Respond(() => service.AddCurrencyPriceAsync(planId, request, ct), created: true, location: "api/plans");
            })
            .Produces<System.Collections.Generic.IReadOnlyList<CurrencyPriceDto>>()
            .WithTags("AdminBillingEndpoints");
    }
}

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, BillingService service, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Respond(() => service.SetNextBillingDateAsync(subscriptionId, request.Date, ct));
            })
            .Produces<NextBillingDateResponse>()
            .WithTags("AdminBillingEndpoints");
    }
}
