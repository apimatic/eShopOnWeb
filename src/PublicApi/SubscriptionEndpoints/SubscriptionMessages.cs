using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required]
    public string ProductHandle { get; set; } = "";
}

public class SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public class SubscribeResponse(Subscription subscription, Guid correlationId) : BaseResponse(correlationId)
{
    public Subscription Subscription { get; } = subscription;
}

public class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}

internal static class ShopperIdentity
{
    public static Task<ApplicationUser?> FindShopperAsync(this UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        // Older PublicApi tokens carry only the Identity username.
        return users.GetUserId(principal) == null && principal.Identity?.Name is string name
            ? users.FindByNameAsync(name)
            : users.GetUserAsync(principal);
    }
}
