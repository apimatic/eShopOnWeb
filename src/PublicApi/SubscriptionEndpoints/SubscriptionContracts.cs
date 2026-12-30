using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions.</summary>
public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Body of POST /api/subscriptions/{id}/switch.</summary>
public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Request flowing into the handlers: the caller's identity comes from the JWT, never from the body.</summary>
public class SubscriptionRequest : BaseRequest
{
    [JsonIgnore] public SubscriptionUser User { get; set; } = null!;
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    [JsonIgnore] public CancellationToken Cancellation { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public static class SubscriptionCaller
{
    /// <summary>Resolves the eShopOnWeb user (stable id + email) from the JWT's identity.</summary>
    public static async Task<SubscriptionUser?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.Identity?.Name;
        if (string.IsNullOrEmpty(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        var email = user.Email ?? user.UserName;
        return string.IsNullOrWhiteSpace(email) ? null : new SubscriptionUser(user.Id, email);
    }
}
