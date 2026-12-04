using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Helpers shared by the billing endpoints: caller identity and top-level body fields.</summary>
internal static class BillingInput
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static string Caller(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new BillingException(401, "The token carries no user name.");

    public static string RequiredString(JsonElement body, string what, params string[] names)
    {
        if (body.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (!TryGet(body, name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())) return v.GetString()!.Trim();
                if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
                throw BillingException.BadRequest($"{what} must be a non-empty string.");
            }
        }
        throw BillingException.BadRequest($"{what} is required.");
    }

    public static decimal RequiredDecimal(JsonElement body, string what, params string[] names)
    {
        if (body.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (!TryGet(body, name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) && d >= 0) return d;
                if (v.ValueKind == JsonValueKind.String
                    && decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out d) && d >= 0) return d;
                throw BillingException.BadRequest($"{what} must be a non-negative number.");
            }
        }
        throw BillingException.BadRequest($"{what} is required.");
    }

    public static DateOnly ParseDate(string? text, string what)
    {
        if (text != null && DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        if (text != null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var full))
            return DateOnly.FromDateTime(full.DateTime);
        throw BillingException.BadRequest($"{what} must be a real calendar date in the form YYYY-MM-DD.");
    }

    private static bool TryGet(JsonElement body, string name, out JsonElement value)
    {
        foreach (var p in body.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}

/// <summary>Lists the plans the shop offers.</summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (PlanCatalog plans, CancellationToken ct) =>
            {
                var result = await plans.ListAsync(ct);
                return Results.Ok(new { plans = result.Plans, truncated = result.Truncated });
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, with no card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, JsonElement body, SubscriptionService subs, CancellationToken ct) =>
            {
                var handle = BillingInput.RequiredString(body, "planHandle", "planHandle", "handle", "plan");
                var sub = await subs.SubscribeAsync(BillingInput.Caller(user), handle, ct);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>One of the shopper's subscriptions, with <c>paid</c>.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.GetAsync(BillingInput.Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.PauseAsync(BillingInput.Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.ResumeAsync(BillingInput.Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.CancelAsync(BillingInput.Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");

        app.MapPost("api/subscriptions/{subscriptionId:int}/restart",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, SubscriptionService subs, CancellationToken ct) =>
                Results.Ok(await subs.RestartAsync(BillingInput.Caller(user), subscriptionId, ct)))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Switches a subscription (cancelled ones included) to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, JsonElement body, SubscriptionService subs, CancellationToken ct) =>
            {
                var handle = BillingInput.RequiredString(body, "planHandle", "planHandle", "handle", "plan");
                return Results.Ok(await subs.SwitchAsync(BillingInput.Caller(user), subscriptionId, handle, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage on one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = BillingInput.Scheme)] async (ClaimsPrincipal user, int subscriptionId, string? date, SubscriptionService subs, CancellationToken ct) =>
            {
                var day = BillingInput.ParseDate(date, "date");
                return Results.Ok(await subs.UsageAsync(BillingInput.Caller(user), subscriptionId, day, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: add a plan.</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingInput.Scheme)] async (JsonElement body, PlanAdminService admin, CancellationToken ct) =>
            {
                var name = BillingInput.RequiredString(body, "name", "name");
                var price = BillingInput.RequiredDecimal(body, "price", "price", "monthlyPrice");
                var brand = BillingInput.RequiredString(body, "brand", "brand");
                var plan = await admin.CreatePlanAsync(name, price, brand, ct);
                return Results.Created($"api/plans", plan);
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingInput.Scheme)] async (int planId, JsonElement body, PlanAdminService admin, CancellationToken ct) =>
            {
                var currency = BillingInput.RequiredString(body, "currency", "currency").ToUpperInvariant();
                if (currency.Length != 3 || !currency.All(char.IsLetter))
                    throw BillingException.BadRequest("currency must be a three-letter currency code.");
                var price = BillingInput.RequiredDecimal(body, "price", "price");
                return Results.Ok(await admin.SetCurrencyPriceAsync(planId, currency, price, ct));
            })
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Staff: set the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingInput.Scheme)] async (int subscriptionId, JsonElement body, SubscriptionService subs, CancellationToken ct) =>
            {
                var text = BillingInput.RequiredString(body, "date", "date", "nextBillingDate");
                var date = BillingInput.ParseDate(text, "date");
                return Results.Ok(await subs.SetNextBillingDateAsync(subscriptionId, date, ct));
            })
            .WithTags("BillingEndpoints");
    }
}
