using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The eShopOnWeb shopper, resolved from the JWT caller.</summary>
public sealed record BillingUser(string UserName, string Email);

/// <summary>A plan offered for subscription (a Maxio product in the configured product family).</summary>
public sealed class SubscriptionPlan
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public bool? RequiresCreditCard { get; init; }
}

/// <summary>The plan catalogue. <see cref="Truncated"/> is true when the page cap stopped the listing early.</summary>
public sealed record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A subscription as shown to its owner.</summary>
public sealed class SubscriptionSummary
{
    public int? SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public string? State { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price => PriceInCents / 100m;

    /// <summary>Outstanding balance on the subscription (e.g. an unpaid signup invoice).</summary>
    public long? BalanceInCents { get; init; }

    public string? Currency { get; init; }

    /// <summary>How Maxio collects payment (e.g. <c>remittance</c>: the shopper pays invoices).</summary>
    public string? PaymentCollectionMethod { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }

    /// <summary>When Maxio will next assess (bill) the subscription — Maxio <c>next_assessment_at</c>.</summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    /// <summary>End of the current billing period — Maxio <c>current_period_ends_at</c>.</summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>The result of a subscribe call: the subscription, and whether this call created it.</summary>
public sealed record SubscribeResult(SubscriptionSummary Subscription, bool Created);

/// <summary>
/// The single failure type the billing layer raises. Carries a caller-safe message and the HTTP status the
/// caller should see — never an SDK message, type name or request URL.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public int StatusCode { get; }

    /// <summary>Validation messages from Maxio, when it rejected the request.</summary>
    public IReadOnlyList<string> Errors { get; }
}
