using System;

namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

/// <summary>
/// A customer's subscription to a plan in Maxio.
/// </summary>
public sealed record MaxioSubscription
{
    public required long Id { get; init; }

    /// <summary>
    /// Maxio subscription state (e.g. active, trialing, past_due, canceled).
    /// </summary>
    public required string State { get; init; }

    public string? Reference { get; init; }

    public long? CustomerId { get; init; }

    /// <summary>
    /// Handle of the product (plan) this subscription belongs to.
    /// </summary>
    public string? ProductHandle { get; init; }

    public string? ProductName { get; init; }

    /// <summary>
    /// Recurring amount of the plan currently subscribed to, in cents.
    /// </summary>
    public long ProductPriceInCents { get; init; }

    public int? ProductInterval { get; init; }

    public string? ProductIntervalUnit { get; init; }

    public string? Currency { get; init; }

    /// <summary>
    /// When the next payment attempt is scheduled (falls back to the current period end).
    /// </summary>
    public DateTimeOffset? NextBillingAt { get; init; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; init; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public long BalanceInCents { get; init; }

    public bool CancelAtEndOfPeriod { get; init; }

    public string? CancellationMessage { get; init; }
}