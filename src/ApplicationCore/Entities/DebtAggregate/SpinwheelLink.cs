using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;

/// <summary>
/// Links a shopper (identified by the user name in their JWT) to their Spinwheel user,
/// and remembers the balance refresh that is running for them, if any.
/// </summary>
public class SpinwheelLink : BaseEntity, IAggregateRoot
{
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

    public string BuyerId { get; private set; }

    public string SpinwheelUserId { get; private set; }

    public DateTimeOffset LinkedOn { get; private set; }

    /// <summary>The extRequestId of the balance refresh still running at Spinwheel, if any.</summary>
    public string? PendingRefreshRequestId { get; private set; }

    public DateTimeOffset? PendingRefreshStartedOn { get; private set; }

    /// <summary>Optimistic concurrency token; changes on every update.</summary>
    public Guid Version { get; private set; }

    public bool HasPendingRefresh => PendingRefreshRequestId != null;

    public void StartRefresh(string extRequestId, DateTimeOffset startedOn)
    {
        PendingRefreshRequestId = Guard.Against.NullOrWhiteSpace(extRequestId, nameof(extRequestId));
        PendingRefreshStartedOn = startedOn;
        Version = Guid.NewGuid();
    }

    public void ClearRefresh()
    {
        PendingRefreshRequestId = null;
        PendingRefreshStartedOn = null;
        Version = Guid.NewGuid();
    }
}
