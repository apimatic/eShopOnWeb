using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared identity resolution and error mapping for the subscription endpoints.</summary>
public static class SubscriptionEndpointSupport
{
    /// <summary>Maps the JWT identity (Name claim) to the Maxio customer identity. Null = not a known user.</summary>
    public static async Task<MaxioUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await userManager.FindByNameAsync(name);
        if (user is null) return null;

        var email = string.IsNullOrWhiteSpace(user.Email) ? name : user.Email!;
        var local = email.Split('@')[0];
        return new MaxioUser(user.Id, email, string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "eShop");
    }

    public static async Task<IResult> ExecuteAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
        Func<MaxioUser, Task<IResult>> action)
    {
        var user = await ResolveUserAsync(principal, userManager);
        if (user is null) return Results.Unauthorized();
        return await ExecuteAsync(() => action(user));
    }

    public static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: (int)ex.Status);
        }
    }
}

public class PlanItem
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionItem
{
    public int Id { get; set; }
    public string State { get; set; } = "";
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionItem From(SubscriptionDto d) => new()
    {
        Id = d.Id, State = d.State, PlanHandle = d.PlanHandle, PlanName = d.PlanName, PriceInCents = d.PriceInCents,
        Price = d.Price, NextBillingAt = d.NextBillingAt, CurrentPeriodEndsAt = d.CurrentPeriodEndsAt, CanceledAt = d.CanceledAt
    };
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionItem Subscription { get; set; } = new();
}

public class PlanHandleRequest : BaseRequest
{
    /// <summary>Handle of one of the plans listed by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}
