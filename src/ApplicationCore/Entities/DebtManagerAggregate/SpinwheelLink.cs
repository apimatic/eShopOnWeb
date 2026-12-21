using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

/// <summary>
/// Links a signed-in shopper (the JWT user name, as <see cref="BasketAggregate.Basket.BuyerId"/>) to the
/// Spinwheel user that holds their debts. It also remembers the shopper's latest balance refresh so a
/// later request can pick that refresh up instead of starting another one. The refresh id only points
/// at the refresh: Spinwheel's status for it decides what happens next, so it never blocks a request.
/// </summary>
public class SpinwheelLink : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; private set; }
    public string SpinwheelUserId { get; private set; }

    /// <summary>The <c>extRequestId</c> of the shopper's latest balance refresh, if any.</summary>
    public string? RefreshRequestId { get; private set; }

    /// <summary>When the app created <see cref="RefreshRequestId"/> (UTC).</summary>
    public DateTimeOffset? RefreshRequestedOn { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private SpinwheelLink() { }
    #pragma warning restore CS8618

    public SpinwheelLink(string buyerId, string spinwheelUserId)
    {
        BuyerId = Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        SpinwheelUserId = Guard.Against.NullOrWhiteSpace(spinwheelUserId, nameof(spinwheelUserId));
    }

    /// <summary>Points the link at another Spinwheel user; a refresh of the previous user no longer applies.</summary>
    public void RelinkTo(string spinwheelUserId)
    {
        Guard.Against.NullOrWhiteSpace(spinwheelUserId, nameof(spinwheelUserId));
        if (string.Equals(SpinwheelUserId, spinwheelUserId, StringComparison.Ordinal))
        {
            return;
        }

        SpinwheelUserId = spinwheelUserId;
        RefreshRequestId = null;
        RefreshRequestedOn = null;
    }

    public void StartRefresh(string refreshRequestId, DateTimeOffset requestedOn)
    {
        RefreshRequestId = Guard.Against.NullOrWhiteSpace(refreshRequestId, nameof(refreshRequestId));
        RefreshRequestedOn = requestedOn;
    }
}
