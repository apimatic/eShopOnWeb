using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;

/// <summary>
/// Links a shopper (the buyer id carried in their JWT) to the Spinwheel user that holds their debts.
/// Also remembers the balance refresh the shopper last started, so a repeated request resumes it
/// instead of starting another one.
/// </summary>
public class SpinwheelLink : BaseEntity, IAggregateRoot
{
    public string BuyerId { get; private set; }
    public string SpinwheelUserId { get; private set; }
    public DateTimeOffset LinkedOn { get; private set; }

    /// <summary>The extRequestId sent to Spinwheel for the shopper's latest balance refresh, until it is settled.</summary>
    public string? PendingRefreshId { get; private set; }
    public DateTimeOffset? PendingRefreshStartedOn { get; private set; }

    /// <summary>Changes on every update; EF uses it as an optimistic-concurrency token.</summary>
    public Guid Version { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SpinwheelLink() { }
#pragma warning restore CS8618

    public SpinwheelLink(string buyerId, string spinwheelUserId, DateTimeOffset linkedOn)
    {
        BuyerId = Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));
        SpinwheelUserId = Guard.Against.NullOrWhiteSpace(spinwheelUserId, nameof(spinwheelUserId));
        LinkedOn = linkedOn;
        Version = Guid.NewGuid();
    }

    public void StartRefresh(string extRequestId, DateTimeOffset startedOn)
    {
        PendingRefreshId = Guard.Against.NullOrWhiteSpace(extRequestId, nameof(extRequestId));
        PendingRefreshStartedOn = startedOn;
        Version = Guid.NewGuid();
    }

    public void ClearRefresh()
    {
        PendingRefreshId = null;
        PendingRefreshStartedOn = null;
        Version = Guid.NewGuid();
    }
}
