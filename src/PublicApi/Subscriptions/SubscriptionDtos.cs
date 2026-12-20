using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Identity data needed to create the Maxio customer. The user key is the eShopOnWeb user id,
/// resolved from the JWT name claim through UserManager.
/// </summary>
public sealed record SubscriptionUser(string UserKey, string Email, string FirstName, string LastName)
{
    public static SubscriptionUser From(ApplicationUser user)
    {
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName ?? string.Empty : user.Email;
        var localPart = email.Split('@', 2)[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, 2, StringSplitOptions.RemoveEmptyEntries);

        // Identity does not store given/family names. Derive deterministic, non-empty values
        // from the email local part rather than inventing a provider default.
        var firstName = parts.Length > 0 ? parts[0] : localPart;
        var lastName = parts.Length > 1 ? parts[1] : "Customer";

        if (string.IsNullOrWhiteSpace(firstName))
        {
            firstName = "eShop";
        }

        return new SubscriptionUser(user.Id, email, firstName, lastName);
    }
}

public sealed class SubscriptionPlanDto
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? PricePointId { get; set; }
    public string? PricePointHandle { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Description { get; set; }
}

public sealed class SubscriptionPlanListDto
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public int PageCount { get; set; }
    public bool Truncated { get; set; }
}

public sealed class SubscriptionConfirmationDto
{
    public int? SubscriptionId { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public sealed class SubscriptionListDto
{
    public List<SubscriptionConfirmationDto> Subscriptions { get; set; } = new();
}
