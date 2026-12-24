using System;
using Microsoft.eShopWeb.Infrastructure.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Billing;

public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? MaxioCustomerId { get; set; }

    public string Status { get; set; } = BillingClaimStatus.Pending;

    public DateTimeOffset ClaimedUtc { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }
}

public class MaxioSubscriptionLink
{
    public string ClaimKey { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? MaxioCustomerId { get; set; }

    public int? MaxioSubscriptionId { get; set; }

    public string Status { get; set; } = BillingClaimStatus.Pending;

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? State { get; set; }

    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset ClaimedUtc { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }
}