using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The eShopOnWeb user a billing call is made for. <see cref="CustomerReference"/> is the Maxio customer
/// <c>reference</c> — unique per Maxio site, so it is what makes "ensure a customer exists" idempotent.
/// It derives from the Identity user name, which eShopOnWeb never changes after registration (the account
/// page changes the e-mail, not the user name) and which survives an in-memory identity store re-seed.
/// </summary>
public sealed record Subscriber(string UserName, string Email)
{
    public const string ReferencePrefix = "eshop-";

    public string CustomerReference => ReferencePrefix + UserName.Trim().ToLowerInvariant();

    /// <summary>Maxio requires a first and last name; eShopOnWeb stores neither, so derive them from the e-mail.</summary>
    public (string FirstName, string LastName) DisplayName
    {
        get
        {
            var local = Email.Split('@')[0];
            var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries);
            var text = CultureInfo.InvariantCulture.TextInfo;
            return parts.Length >= 2
                ? (text.ToTitleCase(parts[0]), text.ToTitleCase(string.Join(' ', parts.Skip(1))))
                : (text.ToTitleCase(parts.Length == 1 ? parts[0] : "eShop"), "Customer");
        }
    }
}

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    /// <summary>Billing every <see cref="Interval"/> <see cref="IntervalUnit"/>s (e.g. 1 month).</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    /// <summary>Maxio's subscription state, verbatim (e.g. <c>active</c>, <c>canceled</c>).</summary>
    public string State { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>When Maxio will next bill the subscription; null once it no longer renews.</summary>
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>A plan list; <see cref="Truncated"/> is true when the page cap stopped the walk before the end.</summary>
public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

/// <summary>A subscription list; <see cref="Truncated"/> is true when the page cap stopped the walk before the end.</summary>
public sealed record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);
